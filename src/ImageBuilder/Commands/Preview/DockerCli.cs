// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.DockerTools.Common;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed class DockerCli(
    IProcessRunner processRunner,
    IRegistryCredentialsProvider credentialsProvider,
    ILogger<DockerCli> logger) : IAsyncDisposable, IDisposable
{
    // BUILDX_NO_DEFAULT_ATTESTATIONS=1 prevents BuildKit on containerd image stores (such as
    // Docker Desktop) from attaching OCI provenance attestation manifests by default, which
    // would wrap single-platform builds in an OCI image index.
    private static readonly Dictionary<string, string> DefaultEnvironment = new()
    {
        ["BUILDKIT_PROGRESS"] = "plain",
        ["BUILDX_NO_DEFAULT_ATTESTATIONS"] = "1"
    };

    private readonly SemaphoreSlim _loginGate = new(initialCount: 1, maxCount: 1);
    private readonly HashSet<string> _checkedRegistries = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly HashSet<string> _loggedInRegistries = [with(StringComparer.OrdinalIgnoreCase)];
    private int _isDisposed;

    public async Task<string> GetPlatformAsync(CancellationToken cancellationToken)
    {
        // Expected output: "<os>/<arch>", e.g. "linux/amd64", "linux/arm64", or "windows/amd64" (no variant).
        ProcessTextOutput processOutput = await RunCheckedAsync(
            arguments: ["version", "--format", "{{.Server.Os}}/{{.Server.Arch}}"],
            logLevel: LogLevel.Debug,
            standardInput: null,
            cancellationToken: cancellationToken);

        string platform = processOutput.StandardOutput.Trim();
        if (string.IsNullOrEmpty(platform))
        {
            throw new InvalidOperationException("Failed to determine local Docker platform.");
        }

        return platform;
    }

    public async Task PullAsync(
        string imageReference,
        string platform,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedForReferenceAsync(imageReference, cancellationToken);
        await RunCheckedAsync(
            arguments: ["pull", "--platform", platform, imageReference],
            logLevel: LogLevel.Information,
            standardInput: null,
            cancellationToken: cancellationToken);
    }

    public Task TagAsync(
        string sourceReference,
        string targetReference,
        CancellationToken cancellationToken) =>
        RunCheckedAsync(
            arguments: ["tag", sourceReference, targetReference],
            logLevel: LogLevel.Information,
            standardInput: null,
            cancellationToken: cancellationToken);

    public async Task BuildAsync(
        string platform,
        string dockerfileFilePath,
        string buildContextDirectoryPath,
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, string> buildArgs,
        bool noCache,
        IReadOnlyList<string> extraOptions,
        IEnumerable<string> sourceRegistries,
        CancellationToken cancellationToken)
    {
        foreach (string registry in sourceRegistries)
        {
            await EnsureAuthenticatedAsync(registry, cancellationToken);
        }

        List<string> arguments = ["build", "--platform", platform];

        if (noCache)
        {
            arguments.Add("--no-cache");
        }

        foreach (string tag in tags)
        {
            arguments.AddRange(["-t", tag]);
        }

        arguments.AddRange(["-f", dockerfileFilePath]);

        foreach ((string key, string value) in buildArgs)
        {
            arguments.AddRange(["--build-arg", $"{key}={value}"]);
        }

        arguments.AddRange(extraOptions);
        arguments.Add(buildContextDirectoryPath);

        await RunCheckedAsync(
            arguments: [.. arguments],
            logLevel: LogLevel.Information,
            standardInput: null,
            cancellationToken: cancellationToken);
    }

    public async Task PushAsync(string imageReference, CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedForReferenceAsync(imageReference, cancellationToken);
        await RunCheckedAsync(
            arguments: ["push", imageReference],
            logLevel: LogLevel.Information,
            standardInput: null,
            cancellationToken: cancellationToken);
    }

    public async Task CreateImageIndexAsync(
        IReadOnlyList<string> tagReferences,
        IReadOnlyList<string> manifestReferences,
        CancellationToken cancellationToken)
    {
        if (tagReferences.Count == 0)
        {
            throw new ArgumentException("At least one tag reference is required to create an image index.", nameof(tagReferences));
        }

        string[] references = [.. tagReferences, .. manifestReferences];
        foreach (string reference in references)
        {
            await EnsureAuthenticatedForReferenceAsync(reference, cancellationToken);
        }

        List<string> arguments = ["buildx", "imagetools", "create"];

        foreach (string tagReference in tagReferences)
        {
            arguments.AddRange(["-t", tagReference]);
        }

        arguments.AddRange(manifestReferences);

        await RunCheckedAsync(
            arguments: [.. arguments],
            logLevel: LogLevel.Information,
            standardInput: null,
            cancellationToken: cancellationToken);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        string[] registriesToLogout;
        await _loginGate.WaitAsync();
        try
        {
            registriesToLogout = [.. _loggedInRegistries];
            _loggedInRegistries.Clear();
            _checkedRegistries.Clear();
        }
        finally
        {
            _loginGate.Release();
        }

        foreach (string registry in registriesToLogout)
        {
            try
            {
                await RunCheckedAsync(
                    arguments: ["logout", registry],
                    logLevel: LogLevel.Information,
                    standardInput: null,
                    cancellationToken: CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to log out of registry '{Registry}'.", registry);
            }
        }

        _loginGate.Dispose();
    }

    private Task EnsureAuthenticatedForReferenceAsync(string imageReference, CancellationToken cancellationToken)
    {
        string registry = ImageName.ParseNormalized(imageReference).Registry;
        return EnsureAuthenticatedAsync(registry, cancellationToken);
    }

    private async Task EnsureAuthenticatedAsync(string? registry, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(registry))
        {
            return;
        }

        await _loginGate.WaitAsync(cancellationToken);
        try
        {
            if (_checkedRegistries.Contains(registry))
            {
                return;
            }

            RegistryCredentials? credentials = await credentialsProvider.GetCredentialsAsync(
                registry: registry,
                credsHost: null,
                cancellationToken: cancellationToken);

            if (credentials is null)
            {
                _checkedRegistries.Add(registry);
                return;
            }

            await RunCheckedAsync(
                arguments: ["login", "-u", credentials.Username, "--password-stdin", registry],
                logLevel: LogLevel.Information,
                standardInput: $"{credentials.Password}\n",
                cancellationToken: cancellationToken);

            _checkedRegistries.Add(registry);
            _loggedInRegistries.Add(registry);
        }
        finally
        {
            _loginGate.Release();
        }
    }

    private async Task<ProcessTextOutput> RunCheckedAsync(
        string[] arguments,
        LogLevel logLevel,
        string? standardInput,
        CancellationToken cancellationToken)
    {
        string argumentsText = string.Join(' ', arguments);
        string environmentText = string.Join(", ", DefaultEnvironment.Select(pair => $"{pair.Key}={pair.Value}"));

        logger.Log(logLevel, "Running: docker {Arguments}", argumentsText);
        logger.Log(logLevel, "Env: {Environment}", environmentText);

        ProcessTextOutput processOutput;
        using (logger.BeginScope("docker"))
        {
            processOutput = await processRunner.RunAsync(
                fileName: "docker",
                arguments: arguments,
                environment: DefaultEnvironment,
                standardInput: standardInput,
                onOutputLine: line => logger.Log(logLevel, "{DockerOutput}", line.Content),
                cancellationToken: cancellationToken);
        }

        if (processOutput.ExitStatus.ExitCode != 0)
        {
            throw new DockerCommandException(arguments, processOutput.ExitStatus.ExitCode);
        }

        return processOutput;
    }
}

public sealed class DockerCommandException(IEnumerable<string> arguments, int exitCode)
    : Exception($"Command 'docker {string.Join(' ', arguments)}' exited with exit code {exitCode}.");

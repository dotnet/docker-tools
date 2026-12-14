// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.DockerTools.Common;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal sealed class DockerCli(
    IProcessRunner processRunner,
    IRegistryCredentialsProvider credentialsProvider,
    ILogger<DockerCli> logger)
{
    private static readonly Dictionary<string, string> DefaultEnvironment = new()
    {
        ["BUILDKIT_PROGRESS"] = "plain"
    };

    public async Task<IAsyncDisposable> LoginAsync(string? registry, CancellationToken cancellationToken)
    {
        if (registry is null)
        {
            return NoLogin.Instance;
        }

        RegistryCredentials? credentials = await credentialsProvider.GetCredentialsAsync(
            registry: registry,
            credsHost: null,
            cancellationToken: cancellationToken);

        if (credentials is null)
        {
            return NoLogin.Instance;
        }

        await RunCheckedAsync(
            arguments: ["login", "-u", credentials.Username, "--password-stdin", registry],
            logLevel: LogLevel.Information,
            standardInput: $"{credentials.Password}\n",
            cancellationToken: cancellationToken);

        return new LoginLease(registry, this, logger);
    }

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

    public Task CreateImageIndexAsync(
        IReadOnlyList<string> tagReferences,
        IReadOnlyList<string> manifestReferences,
        CancellationToken cancellationToken)
    {
        if (tagReferences.Count == 0)
        {
            throw new ArgumentException("At least one tag reference is required to create an image index.", nameof(tagReferences));
        }

        List<string> arguments = ["buildx", "imagetools", "create"];

        foreach (string tagReference in tagReferences)
        {
            arguments.AddRange(["-t", tagReference]);
        }

        arguments.AddRange(manifestReferences);

        return RunCheckedAsync(
            arguments: [.. arguments],
            logLevel: LogLevel.Information,
            standardInput: null,
            cancellationToken: cancellationToken);
    }

    private async Task<ProcessTextOutput> RunCheckedAsync(
        string[] arguments,
        LogLevel logLevel,
        string? standardInput,
        CancellationToken cancellationToken)
    {
        string argumentsText = string.Join(' ', arguments);
        string environmentText = $"[{string.Join(", ", DefaultEnvironment.Select(pair => $"{pair.Key}={pair.Value}"))}]";

        logger.Log(logLevel, "Running: docker {Arguments} (env: {Environment})", argumentsText, environmentText);

        ProcessTextOutput processOutput = await processRunner.RunAsync(
            fileName: "docker",
            arguments: arguments,
            environment: DefaultEnvironment,
            standardInput: standardInput,
            onOutputLine: line => Console.WriteLine(line.Content),
            cancellationToken: cancellationToken);

        if (processOutput.ExitStatus.ExitCode != 0)
        {
            throw new DockerCommandException(arguments, processOutput.ExitStatus.ExitCode);
        }

        return processOutput;
    }

    private sealed class LoginLease(string registry, DockerCli dockerCli, ILogger logger) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await dockerCli.RunCheckedAsync(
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
    }

    private sealed class NoLogin : IAsyncDisposable
    {
        public static NoLogin Instance { get; } = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class DockerCommandException(IEnumerable<string> arguments, int exitCode)
    : Exception($"Command 'docker {string.Join(' ', arguments)}' exited with exit code {exitCode}.");

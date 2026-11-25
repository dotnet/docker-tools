// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed class DockerImageBuilder(ILogger<DockerImageBuilder> logger)
{
    // On containerd image stores (such as Docker Desktop), BuildKit attaches a provenance attestation
    // by default, turning single-platform builds into OCI image indexes rather than image manifests.
    // Setting this env var disables default attestations while being ignored by legacy/Windows builders
    // (which reject --provenance=false as an unknown flag).
    private static readonly KeyValuePair<string, string>[] BuildEnvironment =
    [
        new(key: "BUILDX_NO_DEFAULT_ATTESTATIONS", value: "1")
    ];

    public async Task<string> GetPlatformAsync(CancellationToken cancellationToken)
    {
        // Expected output: "<os>/<arch>", e.g. "linux/amd64", "linux/arm64", or "windows/amd64" (no variant).
        string output = await CaptureAsync(
            ["version", "--format", "{{.Server.Os}}/{{.Server.Arch}}"],
            cancellationToken);

        string platform = output.Trim();
        if (string.IsNullOrEmpty(platform))
        {
            throw new InvalidOperationException("Failed to determine local Docker platform.");
        }

        return platform;
    }

    public Task BuildAsync(BuildStep step, CancellationToken cancellationToken)
    {
        List<string> arguments = ["build", "--platform", step.Platform];

        foreach (ImageReference reference in step.Tags)
        {
            string tag = reference.ToString();
            arguments.Add("-t");
            arguments.Add(tag);
        }

        arguments.Add("-f");
        arguments.Add(step.DockerfilePath);
        arguments.Add(step.BuildContextPath);

        return RunAsync(arguments, BuildEnvironment, cancellationToken);
    }

    public async Task PushAsync(
        ImageReference source,
        ImageReference destination,
        CancellationToken cancellationToken)
    {
        string sourceRef = source.ToString();
        string destinationRef = destination.ToString();

        if (destination != source)
        {
            await RunAsync(["tag", sourceRef, destinationRef], [], cancellationToken);
        }

        await RunAsync(["push", destinationRef], [], cancellationToken);
    }

    public async Task<string> GetDigestAsync(ImageReference reference, CancellationToken cancellationToken)
    {
        string imageRef = reference.ToString();
        string output = await CaptureAsync(
            ["image", "inspect", "--format", "{{json .RepoDigests}}", imageRef],
            cancellationToken);

        string[] repoDigests = JsonSerializer.Deserialize<string[]>(output) ?? [];
        string prefix = GetRepoDigestPrefix(reference);

        foreach (string repoDigest in repoDigests)
        {
            if (repoDigest.StartsWith(prefix, StringComparison.Ordinal))
            {
                return repoDigest[prefix.Length..];
            }
        }

        throw new InvalidOperationException($"Could not determine digest for '{imageRef}'.");
    }

    private static string GetRepoDigestPrefix(ImageReference reference)
    {
        string? registry = reference.Registry;
        string repository = reference.Repository;

        if (registry is null
            || registry.Equals("docker.io", StringComparison.OrdinalIgnoreCase)
            || registry.Equals("index.docker.io", StringComparison.OrdinalIgnoreCase))
        {
            const string libraryPrefix = "library/";
            if (repository.StartsWith(libraryPrefix, StringComparison.Ordinal))
            {
                repository = repository[libraryPrefix.Length..];
            }

            return $"{repository}@";
        }

        return $"{registry}/{repository}@";
    }

    private static ProcessStartInfo CreateDockerStartInfo(
        IEnumerable<string> arguments,
        KeyValuePair<string, string>[] environment)
    {
        ProcessStartInfo startInfo = new("docker");
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach ((string key, string value) in environment)
        {
            startInfo.Environment[key] = value;
        }

        return startInfo;
    }

    private async Task RunAsync(
        IEnumerable<string> arguments,
        KeyValuePair<string, string>[] environment,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = CreateDockerStartInfo(arguments, environment);
        string argumentsText = string.Join(' ', startInfo.ArgumentList);

        if (environment.Length > 0)
        {
            string envText = string.Join(", ", environment.Select(pair => $"{pair.Key}={pair.Value}"));
            logger.LogInformation("Running: docker {Arguments} (env: {Environment})", argumentsText, envText);
        }
        else
        {
            logger.LogInformation("Running: docker {Arguments}", argumentsText);
        }

        ProcessExitStatus exitStatus = await Process.RunAsync(startInfo, cancellationToken);
        if (exitStatus.Canceled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (exitStatus.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Command 'docker {argumentsText}' failed with exit code {exitStatus.ExitCode}.");
        }
    }

    private async Task<string> CaptureAsync(
        IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
        string argumentsText = string.Join(' ', arguments);
        logger.LogDebug("Running: docker {Arguments}", argumentsText);

        ProcessTextOutput output = await Process.RunAndCaptureTextAsync(
            "docker",
            arguments,
            cancellationToken);

        if (output.ExitStatus.Canceled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (output.ExitStatus.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Command 'docker {argumentsText}' failed with exit code {output.ExitStatus.ExitCode}: {output.StandardError}");
        }

        return output.StandardOutput;
    }
}

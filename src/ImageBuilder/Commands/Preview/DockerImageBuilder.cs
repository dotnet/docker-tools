// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed class DockerImageBuilder(ILogger<DockerImageBuilder> logger)
{
    public static async Task<string> GetPlatformAsync(CancellationToken cancellationToken)
    {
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

    public Task BuildAsync(BuildStep step, bool isDryRun, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = CreateDockerStartInfo(["build", "--platform", step.Platform]);
        startInfo.Environment["BUILDX_NO_DEFAULT_ATTESTATIONS"] = "1";

        foreach (ImageReference reference in step.Tags)
        {
            string tag = reference.ToString();
            startInfo.ArgumentList.Add("-t");
            startInfo.ArgumentList.Add(tag);
        }

        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add(step.DockerfilePath);
        startInfo.ArgumentList.Add(step.BuildContextPath);

        string argumentsText = string.Join(' ', startInfo.ArgumentList);
        string displayCommand = $"BUILDX_NO_DEFAULT_ATTESTATIONS=1 docker {argumentsText}";

        return RunAsync(startInfo, displayCommand, isDryRun, cancellationToken);
    }

    public async Task PushAsync(
        ImageReference source,
        ImageReference destination,
        bool isDryRun,
        CancellationToken cancellationToken)
    {
        string sourceRef = source.ToString();
        string destinationRef = destination.ToString();

        if (destination != source)
        {
            await RunDockerAsync(["tag", sourceRef, destinationRef], isDryRun, cancellationToken);
        }

        await RunDockerAsync(["push", destinationRef], isDryRun, cancellationToken);
    }

    public static async Task<string> GetDigestAsync(ImageReference reference, CancellationToken cancellationToken)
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

    private Task RunDockerAsync(
        IEnumerable<string> arguments,
        bool isDryRun,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = CreateDockerStartInfo(arguments);
        string argumentsText = string.Join(' ', startInfo.ArgumentList);
        string displayCommand = $"docker {argumentsText}";

        return RunAsync(startInfo, displayCommand, isDryRun, cancellationToken);
    }

    private static ProcessStartInfo CreateDockerStartInfo(IEnumerable<string> arguments)
    {
        ProcessStartInfo startInfo = new("docker");
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private async Task RunAsync(
        ProcessStartInfo startInfo,
        string displayCommand,
        bool isDryRun,
        CancellationToken cancellationToken)
    {
        if (isDryRun)
        {
            logger.LogInformation("Dry run: {Command}", displayCommand);
            return;
        }

        logger.LogInformation("Running: {Command}", displayCommand);
        ProcessExitStatus exitStatus = await Process.RunAsync(startInfo, cancellationToken);
        if (exitStatus.Canceled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (exitStatus.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Command '{displayCommand}' failed with exit code {exitStatus.ExitCode}.");
        }
    }

    private static async Task<string> CaptureAsync(
        IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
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
            string argumentsText = string.Join(' ', arguments);
            throw new InvalidOperationException(
                $"Command 'docker {argumentsText}' failed with exit code {output.ExitStatus.ExitCode}: {output.StandardError}");
        }

        return output.StandardOutput;
    }
}

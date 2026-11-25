// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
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

    public async Task BuildAsync(BuildStep step, bool isDryRun, CancellationToken cancellationToken)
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

        string argumentsText = string.Join(' ', arguments);
        string command = $"docker {argumentsText}";

        if (isDryRun)
        {
            logger.LogInformation("Dry run ({PlatformKey}): {Command}", step.Key, command);
            return;
        }

        logger.LogInformation("Building {PlatformKey}: {Command}", step.Key, command);
        ProcessExitStatus exitStatus = await Process.RunAsync("docker", arguments, cancellationToken: cancellationToken);
        if (exitStatus.Canceled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (exitStatus.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Build for platform '{step.Key}' failed with exit code {exitStatus.ExitCode}: '{command}'.");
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

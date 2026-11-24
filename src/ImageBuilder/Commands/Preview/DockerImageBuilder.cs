// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed record BuildStepResult(PlatformKey Key, string Command);

public sealed class DockerImageBuilder(ILogger<DockerImageBuilder> logger)
{
    public static string FormatCommand(BuildStep step)
    {
        ProcessStartInfo startInfo = CreateBuildProcessStartInfo(step);
        return FormatCommand(startInfo);
    }

    public async Task<BuildStepResult> BuildAsync(BuildStep step, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = CreateBuildProcessStartInfo(step);
        string command = FormatCommand(startInfo);

        logger.LogInformation("Running: {Command}", command);
        ProcessExitStatus exitStatus = await Process.RunAsync(startInfo, cancellationToken);
        if (exitStatus.Canceled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (exitStatus.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Build for platform '{step.Key}' failed with exit code {exitStatus.ExitCode}: '{command}'.");
        }

        return new BuildStepResult(step.Key, command);
    }

    private static ProcessStartInfo CreateBuildProcessStartInfo(BuildStep step)
    {
        ProcessStartInfo startInfo = new("docker");
        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add("--platform");
        startInfo.ArgumentList.Add(step.Platform);

        foreach (ImageReference reference in step.Tags)
        {
            string tag = reference.ToString();
            startInfo.ArgumentList.Add("-t");
            startInfo.ArgumentList.Add(tag);
        }

        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add(step.DockerfilePath);
        startInfo.ArgumentList.Add(step.BuildContextPath);

        return startInfo;
    }

    private static string FormatCommand(ProcessStartInfo startInfo)
    {
        string arguments = string.Join(' ', startInfo.ArgumentList);
        return $"{startInfo.FileName} {arguments}";
    }
}

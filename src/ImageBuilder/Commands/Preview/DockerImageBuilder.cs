// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed partial class DockerImageBuilder(ILogger<DockerImageBuilder> logger)
{
    // On containerd image stores (such as Docker Desktop), BuildKit attaches a provenance attestation
    // by default, turning single-platform builds into OCI image indexes rather than image manifests.
    // Setting this env var disables default attestations while being ignored by legacy/Windows builders
    // (which reject --provenance=false as an unknown flag).
    private static readonly KeyValuePair<string, string>[] BuildEnvironment =
    [
        new(key: "BUILDX_NO_DEFAULT_ATTESTATIONS", value: "1")
    ];

    // Expected final stdout line from `docker push <ref>`:
    //   "1.0-amd64: digest: sha256:161781c1... size: 669"
    [GeneratedRegex(@": digest: (?<digest>[a-z0-9+._-]+:[0-9a-f]+) size: \d+\s*$", RegexOptions.Multiline)]
    private static partial Regex PushDigestPattern { get; }

    public async Task<string> GetPlatformAsync(CancellationToken cancellationToken)
    {
        // Expected output: "<os>/<arch>", e.g. "linux/amd64", "linux/arm64", or "windows/amd64" (no variant).
        string output = await CaptureAsync(
            ["version", "--format", "{{.Server.Os}}/{{.Server.Arch}}"],
            LogLevel.Debug,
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

    public async Task<string> PushAsync(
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

        string output = await CaptureAsync(["push", destinationRef], LogLevel.Information, cancellationToken);
        MatchCollection matches = PushDigestPattern.Matches(output);
        if (matches.Count == 0)
        {
            throw new InvalidOperationException(
                $"Could not parse pushed digest from 'docker push {destinationRef}' output:{Environment.NewLine}{output}");
        }

        Match lastMatch = matches[^1];
        string digest = lastMatch.Groups["digest"].Value;
        logger.LogInformation("Pushed {Reference} ({Digest})", destinationRef, digest);
        return digest;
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
        LogLevel logLevel,
        CancellationToken cancellationToken)
    {
        string argumentsText = string.Join(' ', arguments);
        logger.Log(logLevel, "Running: docker {Arguments}", argumentsText);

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

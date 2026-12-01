// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.DockerTools.Common;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Oras;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed record DockerCommandFailure(string Arguments, ProcessTextOutput Output);

public sealed record DockerPlatformUnavailable;

public sealed record DigestMismatch(PlatformKey Key, IReadOnlyList<string> Digests);

public readonly union DockerCommandError(ProcessFailedToStart, DockerCommandFailure);

public readonly union GetPlatformError(ProcessFailedToStart, DockerCommandFailure, DockerPlatformUnavailable);

public readonly union PushError(ProcessFailedToStart, DockerCommandFailure, DigestMismatch);

public sealed class DockerImageBuilder(
    IOrasService orasService,
    IProcessRunner processRunner,
    ILogger<DockerImageBuilder> logger)
{
    // On containerd image stores (such as Docker Desktop), BuildKit attaches a provenance attestation
    // by default, turning single-platform builds into OCI image indexes rather than image manifests.
    // Setting this env var disables default attestations while being ignored by legacy/Windows builders
    // (which reject --provenance=false as an unknown flag).
    private static readonly Dictionary<string, string> BuildEnvironment = new()
    {
        ["BUILDX_NO_DEFAULT_ATTESTATIONS"] = "1"
    };

    public Task<Result<string, GetPlatformError>> GetPlatformAsync(CancellationToken cancellationToken) =>
        // Expected output: "<os>/<arch>", e.g. "linux/amd64", "linux/arm64", or "windows/amd64" (no variant).
        RunDockerAsync(
                arguments: ["version", "--format", "{{.Server.Os}}/{{.Server.Arch}}"],
                environment: [],
                cancellationToken,
                LogLevel.Debug)
            .MapError(GetPlatformError (error) => error switch
            {
                ProcessFailedToStart e => e,
                DockerCommandFailure e => e,
            })
            .Bind(ParsePlatform);

    private static Result<string, GetPlatformError> ParsePlatform(ProcessTextOutput output)
    {
        string platform = output.StandardOutput.Trim();
        return string.IsNullOrEmpty(platform)
            ? (GetPlatformError)new DockerPlatformUnavailable()
            : platform;
    }

    public Task<Result<ImageManifest, DockerCommandError>> BuildAsync(
        BuildStep step,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        CancellationToken cancellationToken)
    {
        List<string> arguments = ["build", "--platform", step.Platform, "--progress=plain"];

        if (noCache)
        {
            arguments.Add("--no-cache");
        }

        foreach (ImageReference reference in step.Tags)
        {
            string tag = reference.ToString();
            arguments.Add("-t");
            arguments.Add(tag);
        }

        arguments.Add("-f");
        arguments.Add(step.DockerfilePath);

        foreach ((string key, string value) in step.BuildArgs)
        {
            arguments.Add("--build-arg");
            arguments.Add($"{key}={value}");
        }

        arguments.AddRange(dockerBuildOptions);

        arguments.Add(step.BuildContextPath);

        return RunDockerAsync(arguments, BuildEnvironment, cancellationToken)
            .Map(_ => new ImageManifest
            {
                Repository = step.Repository,
                Tags = step.Tags.Select(tag => tag.Tag).ToArray()
            });
    }

    public Task<Result<ImageManifest, PushError>> PushAsync(
        BuildStep step,
        string pushRegistry,
        string repoPrefix,
        CancellationToken cancellationToken)
    {
        string pushedRepository = $"{repoPrefix}{step.Repository}";

        return step.Tags
            .TraverseAsync(source => PushTagAsync(source, pushRegistry, pushedRepository, cancellationToken))
            .MapError(PushError (error) => error switch
            {
                ProcessFailedToStart e => e,
                DockerCommandFailure e => e,
            })
            .Bind(digests => ResolveSingleDigest(step.Key, digests))
            .Map(digest => new ImageManifest
            {
                Registry = pushRegistry,
                Repository = pushedRepository,
                Digest = digest,
                Tags = step.Tags.Select(tag => tag.Tag).ToArray()
            });
    }

    private async Task<Result<string, DockerCommandError>> PushTagAsync(
        ImageReference source,
        string pushRegistry,
        string pushedRepository,
        CancellationToken cancellationToken)
    {
        ImageReference destination = source with
        {
            Registry = pushRegistry,
            Repository = pushedRepository
        };

        string sourceRef = source.ToString();
        string destinationRef = destination.ToString();

        if (destination != source)
        {
            Result<ProcessTextOutput, DockerCommandError> tagResult = await RunDockerAsync(
                arguments: ["tag", sourceRef, destinationRef],
                environment: [],
                cancellationToken);

            if (tagResult is DockerCommandError tagError)
            {
                return tagError;
            }
        }

        Result<ProcessTextOutput, DockerCommandError> pushResult = await RunDockerAsync(
            arguments: ["push", destinationRef],
            environment: [],
            cancellationToken);

        if (pushResult is DockerCommandError pushError)
        {
            return pushError;
        }

        Descriptor descriptor = await orasService.GetDescriptorAsync(destinationRef, cancellationToken);
        return descriptor.Digest;
    }

    private static Result<string, PushError> ResolveSingleDigest(PlatformKey key, IReadOnlyList<string> digests)
    {
        string[] distinctDigests = digests.Distinct(StringComparer.Ordinal).ToArray();
        return distinctDigests.Length == 1
            ? distinctDigests[0]
            : (PushError)new DigestMismatch(key, distinctDigests);
    }

    private Task<Result<ProcessTextOutput, DockerCommandError>> RunDockerAsync(
        IEnumerable<string> arguments,
        Dictionary<string, string> environment,
        CancellationToken cancellationToken,
        LogLevel logLevel = LogLevel.Information)
    {
        string[] args = [.. arguments];
        string argumentsText = string.Join(' ', args);
        string environmentText = $"[{string.Join(", ", environment.Select(pair => $"{pair.Key}={pair.Value}"))}]";

        logger.Log(logLevel, "Running: docker {Arguments} (env: {Environment})", argumentsText, environmentText);

        return processRunner
            .RunAsync(
                fileName: "docker",
                arguments: args,
                environment: environment,
                onOutputLine: line => Console.WriteLine(line.Content),
                cancellationToken: cancellationToken)
            .MapError(error => (DockerCommandError)error)
            .Bind(output => output.ExitStatus.ExitCode switch
            {
                0 => (Result<ProcessTextOutput, DockerCommandError>)output,
                _ => (DockerCommandError)new DockerCommandFailure(argumentsText, output),
            });
    }
}

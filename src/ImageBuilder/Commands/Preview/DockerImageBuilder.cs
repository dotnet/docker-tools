// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Oras;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed record DockerPlatformUnavailable;

public sealed record DigestMismatch(PlatformKey Key, IReadOnlyList<string> Digests);

public readonly union GetPlatformError(ProcessError, DockerPlatformUnavailable);

public readonly union PushError(ProcessError, DigestMismatch);

public sealed class DockerImageBuilder(IOrasService orasService, ProcessRunner processRunner)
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
            .MapError(error => (GetPlatformError)error)
            .Bind(ParsePlatform);

    private static Result<string, GetPlatformError> ParsePlatform(ProcessTextOutput output)
    {
        string platform = output.StandardOutput.Trim();
        return string.IsNullOrEmpty(platform)
            ? (GetPlatformError)new DockerPlatformUnavailable()
            : platform;
    }

    public Task<Result<ImageManifest, ProcessError>> BuildAsync(BuildStep step, CancellationToken cancellationToken)
    {
        List<string> arguments = ["build", "--platform", step.Platform, "--progress=plain"];

        foreach (ImageReference reference in step.Tags)
        {
            string tag = reference.ToString();
            arguments.Add("-t");
            arguments.Add(tag);
        }

        arguments.Add("-f");
        arguments.Add(step.DockerfilePath);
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
            .MapError(error => (PushError)error)
            .Bind(digests => ResolveSingleDigest(step.Key, digests))
            .Map(digest => new ImageManifest
            {
                Registry = pushRegistry,
                Repository = pushedRepository,
                Digest = digest,
                Tags = step.Tags.Select(tag => tag.Tag).ToArray()
            });
    }

    private async Task<Result<string, ProcessError>> PushTagAsync(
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
            Result<ProcessTextOutput, ProcessError> tagResult = await RunDockerAsync(
                arguments: ["tag", sourceRef, destinationRef],
                environment: [],
                cancellationToken);

            if (tagResult is ProcessError tagError)
            {
                return tagError;
            }
        }

        Result<ProcessTextOutput, ProcessError> pushResult = await RunDockerAsync(
            arguments: ["push", destinationRef],
            environment: [],
            cancellationToken);

        if (pushResult is ProcessError pushError)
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

    private Task<Result<ProcessTextOutput, ProcessError>> RunDockerAsync(
        IEnumerable<string> arguments,
        Dictionary<string, string> environment,
        CancellationToken cancellationToken,
        LogLevel outputLogLevel = LogLevel.Information) =>
        processRunner.RunAsync("docker", arguments, environment, cancellationToken, outputLogLevel);
}

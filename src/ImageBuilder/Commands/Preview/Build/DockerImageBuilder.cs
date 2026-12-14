// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Oras;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed class DockerImageBuilder(IOrasService orasService, DockerCli dockerCli)
{
    // On containerd image stores (such as Docker Desktop), BuildKit attaches a provenance attestation by default,
    // which turns single-platform builds into OCI image indexes. Setting this env var disables default attestations.
    private static readonly Dictionary<string, string> BuildEnvironment = new()
    {
        ["BUILDX_NO_DEFAULT_ATTESTATIONS"] = "1"
    };

    public async Task<string> GetPlatformAsync(CancellationToken cancellationToken)
    {
        // Expected output: "<os>/<arch>", e.g. "linux/amd64", "linux/arm64", or "windows/amd64" (no variant).
        DockerCommandResult result = await dockerCli.RunAsync(
            ["version", "--format", "{{.Server.Os}}/{{.Server.Arch}}"],
            logLevel: LogLevel.Debug,
            cancellationToken: cancellationToken);

        string platform = result.EnsureSuccessExitCode().ProcessOutput.StandardOutput.Trim();
        if (string.IsNullOrEmpty(platform))
        {
            throw new InvalidOperationException("Failed to determine local Docker platform.");
        }

        return platform;
    }

    public async Task<ImageManifest> BuildAsync(
        BuildStep step,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        CancellationToken cancellationToken)
    {
        List<string> arguments = CreateBuildArguments(
            step,
            tags: step.ImageReferences.Select(reference => reference.ToString()).ToArray(),
            stagedParentImages: new Dictionary<string, string>(),
            noCache: noCache,
            shouldPush: false,
            dockerBuildOptions: dockerBuildOptions,
            metadataFilePath: null);

        DockerCommandResult result = await dockerCli.RunAsync(
            arguments,
            environment: BuildEnvironment,
            cancellationToken: cancellationToken);
        result.EnsureSuccessExitCode();

        return new ImageManifest
        {
            Repository = step.Repository,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };
    }

    public async Task<BuildImageResult> BuildAndPushAsync(
        BuildStep step,
        RegistryTarget pushTarget,
        IReadOnlyDictionary<string, string> stagedParentImages,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        CancellationToken cancellationToken)
    {
        if (IsLinuxPlatform(step.Platform))
        {
            return await BuildAndPushLinuxAsync(
                step,
                pushTarget,
                stagedParentImages,
                noCache,
                dockerBuildOptions,
                cancellationToken);
        }
        else
        {
            // Windows uses the classic Docker builder, which does not support BuildKit flags
            // (--push, --build-context, --metadata-file). Build locally with canonical manifest
            // tags so downstream FROM lines resolve from the local daemon, then tag and push.
            await BuildAsync(step, noCache, dockerBuildOptions, cancellationToken);
            ImageManifest pushedManifest = await PushAsync(step, pushTarget, cancellationToken);
            return new BuildImageResult(pushedManifest, BaseImages: null);
        }
    }

    private async Task<BuildImageResult> BuildAndPushLinuxAsync(
        BuildStep step,
        RegistryTarget pushTarget,
        IReadOnlyDictionary<string, string> stagedParentImages,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        CancellationToken cancellationToken)
    {
        string destinationRepository = $"{pushTarget.RepoPrefix}{step.Repository}";
        string[] destinationTags = step.ImageReferences
            .Select(source => (source with
            {
                Registry = pushTarget.Registry,
                Repository = destinationRepository
            }).ToString())
            .ToArray();

        string metadataFilePath = Path.Combine(Path.GetTempPath(), $"imagebuilder-metadata-{Guid.NewGuid():N}.json");
        List<string> arguments = CreateBuildArguments(
            step,
            tags: destinationTags,
            stagedParentImages: stagedParentImages,
            noCache: noCache,
            shouldPush: true,
            dockerBuildOptions: dockerBuildOptions,
            metadataFilePath: metadataFilePath);

        try
        {
            DockerCommandResult result = await dockerCli.RunAsync(
                arguments,
                environment: BuildEnvironment,
                cancellationToken: cancellationToken);
            result.EnsureSuccessExitCode();

            BuildMetadataParseResult metadata = await ReadBuildMetadataFileAsync(
                step.Key,
                metadataFilePath,
                cancellationToken);

            string digest = !string.IsNullOrWhiteSpace(metadata.ContainerImageDigest)
                ? metadata.ContainerImageDigest
                : (await orasService.GetDescriptorAsync(destinationTags[0], cancellationToken)).Digest;

            ImageManifest imageManifest = new()
            {
                Registry = pushTarget.Registry,
                Repository = destinationRepository,
                Digest = digest,
                Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
            };

            return new BuildImageResult(imageManifest, metadata.BaseImages);
        }
        finally
        {
            try
            {
                File.Delete(metadataFilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static List<string> CreateBuildArguments(
        BuildStep step,
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, string> stagedParentImages,
        bool noCache,
        bool shouldPush,
        IReadOnlyList<string> dockerBuildOptions,
        string? metadataFilePath)
    {
        List<string> arguments = ["build", "--platform", step.Platform];

        if (shouldPush)
        {
            arguments.Add("--push");
            // Force BuildKit to resolve base images from the registry rather than the local daemon.
            // On classic overlay2 daemons, resolving locally records the local image config ID in
            // provenance materials instead of the pushed registry manifest digest.
            arguments.Add("--pull");
        }

        if (noCache)
        {
            arguments.Add("--no-cache");
        }

        foreach (string tag in tags)
        {
            arguments.AddRange(["-t", tag]);
        }

        arguments.AddRange(["-f", step.DockerfilePath]);

        foreach ((string key, string value) in step.BuildArgs)
        {
            arguments.AddRange(["--build-arg", $"{key}={value}"]);
        }

        // Redirect canonical FROM references to the newly pushed staging image pinned by digest
        // so Dockerfiles can keep canonical FROM lines while BuildKit records real registry digests.
        foreach ((string canonicalImage, string stagedImage) in stagedParentImages)
        {
            arguments.AddRange(["--build-context", $"{canonicalImage}=docker-image://{stagedImage}"]);
        }

        arguments.AddRange(dockerBuildOptions);

        if (metadataFilePath is not null)
        {
            arguments.AddRange(["--metadata-file", metadataFilePath]);
        }

        arguments.Add(step.BuildContextPath);
        return arguments;
    }

    private async Task<BuildMetadataParseResult> ReadBuildMetadataFileAsync(
        PlatformKey platformKey,
        string metadataFilePath,
        CancellationToken cancellationToken)
    {
        string metadataJson;
        try
        {
            metadataJson = File.ReadAllText(metadataFilePath);
        }
        catch (FileNotFoundException ex)
        {
            string versionSummary = await GetDockerVersionSummaryAsync(cancellationToken);
            throw new InvalidOperationException(
                $"BuildKit did not write metadata file '{metadataFilePath}' for platform '{platformKey}'."
                + $" Docker versions: {versionSummary}.",
                ex);
        }

        BuildMetadataParseResult parseResult = BuildMetadataParser.ParseBaseImages(metadataJson);
        if (!parseResult.HasValidProvenance)
        {
            string versionSummary = await GetDockerVersionSummaryAsync(cancellationToken);
            throw new InvalidOperationException(
                $"BuildKit metadata for platform '{platformKey}' is missing valid provenance data."
                + " This typically indicates a version mismatch between docker-buildx and the Docker daemon"
                + " (for example, buildx < 0.26 talking to Docker Engine >= 29.3)."
                + $" Docker versions: {versionSummary}.");
        }

        return parseResult;
    }

    private async Task<string> GetDockerVersionSummaryAsync(CancellationToken cancellationToken)
    {
        try
        {
            DockerCommandResult dockerVersionResult = await dockerCli.RunAsync(
                ["version", "--format", "client={{.Client.Version}}, server={{.Server.Version}}"],
                logLevel: LogLevel.Debug,
                cancellationToken: cancellationToken);
            string dockerVersion = dockerVersionResult.ProcessOutput.ExitStatus.ExitCode == 0
                ? dockerVersionResult.ProcessOutput.StandardOutput.Trim()
                : "unknown";

            DockerCommandResult buildxVersionResult = await dockerCli.RunAsync(
                ["buildx", "version"],
                logLevel: LogLevel.Debug,
                cancellationToken: cancellationToken);
            string buildxVersion = buildxVersionResult.ProcessOutput.ExitStatus.ExitCode == 0
                ? buildxVersionResult.ProcessOutput.StandardOutput.Trim()
                : "unknown";

            return $"{dockerVersion}, buildx={buildxVersion}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return "unavailable";
        }
    }

    private static bool IsLinuxPlatform(string platform) =>
        platform.StartsWith("linux/", StringComparison.OrdinalIgnoreCase);

    private async Task<ImageManifest> PushAsync(
        BuildStep step,
        RegistryTarget pushTarget,
        CancellationToken cancellationToken)
    {
        string destinationRepository = $"{pushTarget.RepoPrefix}{step.Repository}";

        foreach (ImageReference sourceReference in step.ImageReferences)
        {
            await TagAndPushAsync(
                source: sourceReference,
                destination: GetDestination(sourceReference),
                cancellationToken);
        }

        string representativeTag = GetDestination(step.ImageReferences[0]).ToString();
        Descriptor descriptor = await orasService.GetDescriptorAsync(representativeTag, cancellationToken);

        return new ImageManifest
        {
            Registry = pushTarget.Registry,
            Repository = destinationRepository,
            Digest = descriptor.Digest,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };

        ImageReference GetDestination(ImageReference source) => source with
        {
            Registry = pushTarget.Registry,
            Repository = destinationRepository
        };
    }

    private async Task TagAndPushAsync(
        ImageReference source,
        ImageReference destination,
        CancellationToken cancellationToken)
    {
        string destinationReferenceText = destination.ToString();

        if (destination != source)
        {
            DockerCommandResult tagResult = await dockerCli.RunAsync(
                ["tag", source.ToString(), destinationReferenceText],
                cancellationToken: cancellationToken);

            tagResult.EnsureSuccessExitCode();
        }

        DockerCommandResult pushResult =
            await dockerCli.RunAsync(["push", destinationReferenceText], cancellationToken: cancellationToken);

        pushResult.EnsureSuccessExitCode();
    }
}

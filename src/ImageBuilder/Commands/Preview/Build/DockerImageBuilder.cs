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
    private sealed record BuildKitPushOptions(
        IReadOnlyList<ParentImageRedirect> ParentRedirects,
        string MetadataFilePath);

    // On containerd image stores (such as Docker Desktop), BuildKit attaches an OCI provenance attestation
    // manifest by default, which wraps single-platform builds in an OCI image index. This env var disables
    // those attached attestation manifests without affecting --metadata-file provenance (BUILDX_METADATA_PROVENANCE),
    // which stays enabled so we can read resolved base-image digests from the metadata file.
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
            noCache: noCache,
            dockerBuildOptions: dockerBuildOptions,
            buildKitPushOptions: null);

        DockerCommandResult result = await dockerCli.RunAsync(
            arguments,
            environment: BuildEnvironment,
            cancellationToken: cancellationToken);
        result.EnsureSuccessExitCode();

        return new ImageManifest
        {
            Repository = step.Repo.Name,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };
    }

    public async Task<PushedImage> BuildAndPushAsync(
        BuildStep step,
        RegistryTarget pushTarget,
        IReadOnlyList<ParentImageRedirect> parentRedirects,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        CancellationToken cancellationToken)
    {
        if (step.SupportsBuildKit)
        {
            return await BuildAndPushLinuxAsync(
                step,
                pushTarget,
                parentRedirects,
                noCache,
                dockerBuildOptions,
                cancellationToken);
        }
        else
        {
            // Windows uses the classic Docker builder, which does not support BuildKit flags
            // (--push, --build-context, --metadata-file). Build locally with canonical manifest
            // tags so downstream FROM lines resolve from the local daemon, then tag and push.
            // parentRedirects is ignored here because local canonical tags already redirect FROM.
            await BuildAsync(step, noCache, dockerBuildOptions, cancellationToken);
            return await PushClassicAsync(step, pushTarget, cancellationToken);
        }
    }

    private async Task<PushedImage> BuildAndPushLinuxAsync(
        BuildStep step,
        RegistryTarget pushTarget,
        IReadOnlyList<ParentImageRedirect> parentRedirects,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        CancellationToken cancellationToken)
    {
        RepositoryLocation targetLocation = pushTarget.GetRepositoryLocation(step.Repo);
        string[] targetTags = step.ImageReferences
            .Select(reference => targetLocation.WithTag(reference.Tag))
            .ToArray();

        string metadataFilePath = Path.Combine(Path.GetTempPath(), $"imagebuilder-metadata-{Guid.NewGuid():N}.json");
        List<string> arguments = CreateBuildArguments(
            step,
            tags: targetTags,
            noCache: noCache,
            dockerBuildOptions: dockerBuildOptions,
            buildKitPushOptions: new BuildKitPushOptions(parentRedirects, metadataFilePath));

        try
        {
            DockerCommandResult result = await dockerCli.RunAsync(
                arguments,
                environment: BuildEnvironment,
                cancellationToken: cancellationToken);
            result.EnsureSuccessExitCode();

            ParsedBuildMetadata metadata = await ReadBuildMetadataFileAsync(
                step.Key,
                metadataFilePath,
                cancellationToken);

            // Because we redirected built DependsOn parents via --build-context, BuildKit provenance
            // records their target/staging references. Map those back to canonical references here so
            // the --build-context workaround never leaks to callers.
            IReadOnlyList<BaseImage> canonicalBaseImages =
                RewriteRedirectedBaseImages(metadata.BaseImages, parentRedirects);

            return CreatePushedImage(
                step,
                targetLocation,
                digest: metadata.ContainerImageDigest,
                baseImages: canonicalBaseImages);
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
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        BuildKitPushOptions? buildKitPushOptions)
    {
        List<string> arguments = ["build", "--platform", step.Platform];

        if (noCache)
        {
            arguments.Add("--no-cache");
        }

        foreach (string tag in tags)
        {
            arguments.AddRange(["-t", tag]);
        }

        arguments.AddRange(["-f", step.DockerfileFilePath]);

        foreach ((string key, string value) in step.BuildArgs)
        {
            arguments.AddRange(["--build-arg", $"{key}={value}"]);
        }

        if (buildKitPushOptions is not null)
        {
            arguments.Add("--push");
            // Force BuildKit to resolve base images from the registry rather than the local daemon.
            // On classic overlay2 daemons, resolving locally records the local image config ID in
            // provenance materials instead of the pushed registry manifest digest.
            arguments.Add("--pull");

            // Redirect canonical FROM references to the newly pushed target image pinned by digest
            // so Dockerfiles can keep canonical FROM lines while BuildKit records real registry digests.
            foreach (ParentImageRedirect redirect in buildKitPushOptions.ParentRedirects)
            {
                string contextKey = DockerImageReference.FormatBuildKitContextKey(redirect.CanonicalReference);
                arguments.AddRange(["--build-context", $"{contextKey}=docker-image://{redirect.TargetReference}@{redirect.Digest}"]);
            }
        }

        arguments.AddRange(dockerBuildOptions);

        // Pass --metadata-file after user-supplied dockerBuildOptions so caller flags cannot override it.
        if (buildKitPushOptions is not null)
        {
            arguments.AddRange(["--metadata-file", buildKitPushOptions.MetadataFilePath]);
        }

        arguments.Add(step.BuildContextDirectoryPath);
        return arguments;
    }

    private async Task<ParsedBuildMetadata> ReadBuildMetadataFileAsync(
        PlatformKey platformKey,
        string metadataFilePath,
        CancellationToken cancellationToken)
    {
        try
        {
            string metadataJson = File.ReadAllText(metadataFilePath);
            return BuildMetadataParser.Parse(metadataJson);
        }
        catch (FileNotFoundException ex)
        {
            string versionSummary = await GetDockerVersionSummaryAsync(cancellationToken);
            throw new InvalidOperationException(
                $"BuildKit did not write metadata file '{metadataFilePath}' for platform '{platformKey}'."
                + $" Docker versions: {versionSummary}.",
                ex);
        }
        catch (InvalidDataException ex)
        {
            string versionSummary = await GetDockerVersionSummaryAsync(cancellationToken);
            throw new InvalidOperationException(
                $"Failed to read BuildKit metadata for platform '{platformKey}': {ex.Message}"
                + $" Docker versions: {versionSummary}.",
                ex);
        }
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

    private async Task<PushedImage> PushClassicAsync(
        BuildStep step,
        RegistryTarget pushTarget,
        CancellationToken cancellationToken)
    {
        RepositoryLocation targetLocation = pushTarget.GetRepositoryLocation(step.Repo);

        foreach (ImageReference sourceReference in step.ImageReferences)
        {
            await TagAndPushAsync(
                sourceReference: sourceReference.ToString(),
                targetReference: targetLocation.WithTag(sourceReference.Tag),
                cancellationToken);
        }

        string representativeTag = targetLocation.WithTag(step.ImageReferences[0].Tag);
        Descriptor descriptor = await orasService.GetDescriptorAsync(representativeTag, cancellationToken);

        return CreatePushedImage(
            step,
            targetLocation,
            digest: descriptor.Digest,
            baseImages: null);
    }

    private static IReadOnlyList<BaseImage> RewriteRedirectedBaseImages(
        IReadOnlyList<BaseImage> observedBaseImages,
        IReadOnlyList<ParentImageRedirect> parentRedirects)
    {
        if (parentRedirects.Count == 0)
        {
            return observedBaseImages;
        }

        Dictionary<string, string> targetToCanonical = [with(StringComparer.Ordinal)];
        foreach (ParentImageRedirect redirect in parentRedirects)
        {
            targetToCanonical[redirect.TargetReference] = redirect.CanonicalReference;
        }

        return observedBaseImages
            .Select(baseImage => targetToCanonical.TryGetValue(baseImage.Reference, out string? canonicalReference)
                ? baseImage with { Reference = canonicalReference }
                : baseImage)
            .ToArray();
    }

    private static PushedImage CreatePushedImage(
        BuildStep step,
        RepositoryLocation targetLocation,
        string digest,
        IReadOnlyList<BaseImage>? baseImages)
    {
        ImageManifest manifest = new()
        {
            Registry = targetLocation.Registry,
            Repository = targetLocation.Repository,
            Digest = digest,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };

        return new PushedImage(
            Manifest: manifest,
            Digest: digest,
            DigestReference: targetLocation.WithDigest(digest),
            BaseImages: baseImages);
    }

    private async Task TagAndPushAsync(
        string sourceReference,
        string targetReference,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(sourceReference, targetReference, StringComparison.Ordinal))
        {
            DockerCommandResult tagResult = await dockerCli.RunAsync(
                ["tag", sourceReference, targetReference],
                cancellationToken: cancellationToken);

            tagResult.EnsureSuccessExitCode();
        }

        DockerCommandResult pushResult =
            await dockerCli.RunAsync(["push", targetReference], cancellationToken: cancellationToken);

        pushResult.EnsureSuccessExitCode();
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.DockerTools.Common;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;
using Microsoft.DotNet.ImageBuilder.Oras;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed class DockerImageBuilder(
    IProcessRunner processRunner,
    IOrasService orasService,
    ImageInfoMetadataService imageInfoMetadataService,
    ILogger<DockerImageBuilder> logger)
{
    private const string LibraryRepoPrefix = "library/";

    private sealed record BuildStep(
        PlatformKey Key,
        Repo Repo,
        string Platform,
        bool SupportsBuildKit,
        string DockerfileFilePath,
        string BuildContextDirectoryPath,
        IReadOnlyList<ImageReference> ImageReferences,
        IReadOnlyDictionary<string, string> BuildArgs);

    private sealed record BuildKitPushOptions(
        IReadOnlyList<ParentImageRedirect> ParentRedirects,
        string MetadataFilePath);

    // On containerd image stores (such as Docker Desktop), BuildKit attaches an OCI provenance attestation
    // manifest by default, which wraps single-platform builds in an OCI image index. This env var disables
    // those attached attestation manifests without affecting --metadata-file provenance (BUILDX_METADATA_PROVENANCE),
    // which stays enabled so we can read resolved base-image digests from the metadata file.
    private static readonly Dictionary<string, string> BuildEnvironment = new()
    {
        ["BUILDKIT_PROGRESS"] = "plain",
        ["BUILDX_NO_DEFAULT_ATTESTATIONS"] = "1"
    };

    // Only Linux builds currently run on BuildKit (supporting --push, --build-context, and
    // --metadata-file provenance); Windows builds use the classic Docker builder.
    public static bool SupportsBuildKit(ImagePlatform imagePlatform) =>
        imagePlatform.Platform.StartsWith("linux/", StringComparison.OrdinalIgnoreCase);

    public async Task<Dictionary<PlatformKey, ImageManifest>> BuildAsync(
        ManifestFile manifestFile,
        DependencyGraph dependencyGraph,
        IReadOnlyList<PlatformKey> orderedPlatformKeys,
        IReadOnlyDictionary<string, string> buildArgOverrides,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        RegistryTarget? pushTarget,
        CancellationToken cancellationToken)
    {
        List<BuildStep> buildSteps = CreateBuildSteps(manifestFile, dependencyGraph, orderedPlatformKeys, buildArgOverrides);

        if (pushTarget is null)
        {
            return await BuildLocalImagesAsync(buildSteps, noCache, dockerBuildOptions, cancellationToken);
        }

        EnsureAllPlatformsHaveTags(buildSteps);
        return await BuildAndPushImagesAsync(
            dependencyGraph,
            buildSteps,
            pushTarget,
            noCache,
            dockerBuildOptions,
            cancellationToken);
    }

    private async Task<Dictionary<PlatformKey, ImageManifest>> BuildLocalImagesAsync(
        IReadOnlyList<BuildStep> buildSteps,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        CancellationToken cancellationToken)
    {
        Dictionary<PlatformKey, ImageManifest> builtManifests = [];
        foreach (BuildStep buildStep in buildSteps)
        {
            builtManifests[buildStep.Key] = await BuildLocalImageAsync(
                buildStep,
                noCache,
                dockerBuildOptions,
                cancellationToken);
        }

        return builtManifests;
    }

    private async Task<Dictionary<PlatformKey, ImageManifest>> BuildAndPushImagesAsync(
        DependencyGraph dependencyGraph,
        IReadOnlyList<BuildStep> buildSteps,
        RegistryTarget pushTarget,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        CancellationToken cancellationToken)
    {
        ParentImageReferenceMap parentReferenceMap = new(dependencyGraph, pushTarget);
        Dictionary<PlatformKey, ImageManifest> builtManifests = [];
        Dictionary<PlatformKey, string> pushedDigests = [];

        foreach (BuildStep buildStep in buildSteps)
        {
            IReadOnlyList<ParentImageRedirect> parentRedirects =
                parentReferenceMap.GetBuiltParentRedirects(buildStep.Key, pushedDigests);

            (ImageManifest imageManifest, string digest) = buildStep.SupportsBuildKit
                ? await BuildAndPushLinuxAsync(
                    buildStep,
                    pushTarget,
                    parentRedirects,
                    noCache,
                    dockerBuildOptions,
                    cancellationToken)
                : await BuildAndPushClassicAsync(
                    buildStep,
                    pushTarget,
                    noCache,
                    dockerBuildOptions,
                    cancellationToken);

            builtManifests[buildStep.Key] = imageManifest;
            pushedDigests[buildStep.Key] = digest;
        }

        return builtManifests;
    }

    private async Task<ImageManifest> BuildLocalImageAsync(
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

        await RunDockerCheckedAsync(
            arguments: [.. arguments],
            environment: BuildEnvironment,
            logLevel: LogLevel.Information,
            cancellationToken: cancellationToken);

        return new ImageManifest
        {
            Repository = step.Repo.Name,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };
    }

    private async Task<(ImageManifest Manifest, string Digest)> BuildAndPushLinuxAsync(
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
            await RunDockerCheckedAsync(
                arguments: [.. arguments],
                environment: BuildEnvironment,
                logLevel: LogLevel.Information,
                cancellationToken: cancellationToken);

            ParsedBuildMetadata metadata = await ReadBuildMetadataFileAsync(
                step.Key,
                metadataFilePath,
                cancellationToken);

            // Because we redirected built DependsOn parents via --build-context, BuildKit provenance
            // records their target/staging references. Map those back to canonical references here so
            // the --build-context workaround never leaks to callers.
            IReadOnlyList<BaseImage> canonicalBaseImages =
                RewriteRedirectedBaseImages(metadata.BaseImages, parentRedirects);

            string digest = metadata.ContainerImageDigest;
            await imageInfoMetadataService.AttachAsync(
                targetLocation.WithDigest(digest),
                new ImageInfo(canonicalBaseImages),
                cancellationToken);

            return (CreatePushedManifest(step, targetLocation, digest), digest);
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

    private async Task<(ImageManifest Manifest, string Digest)> BuildAndPushClassicAsync(
        BuildStep step,
        RegistryTarget pushTarget,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        CancellationToken cancellationToken)
    {
        // Windows uses the classic Docker builder, which does not support BuildKit flags
        // (--push, --build-context, --metadata-file). Build locally with canonical manifest
        // tags so downstream FROM lines resolve from the local daemon, then tag and push.
        await BuildLocalImageAsync(step, noCache, dockerBuildOptions, cancellationToken);

        RepositoryLocation targetLocation = pushTarget.GetRepositoryLocation(step.Repo);

        foreach (ImageReference sourceReference in step.ImageReferences)
        {
            string sourceTag = sourceReference.ToString();
            string targetTag = targetLocation.WithTag(sourceReference.Tag);
            if (!string.Equals(sourceTag, targetTag, StringComparison.Ordinal))
            {
                await RunDockerCheckedAsync(
                    arguments: ["tag", sourceTag, targetTag],
                    environment: null,
                    logLevel: LogLevel.Information,
                    cancellationToken: cancellationToken);
            }

            await RunDockerCheckedAsync(
                arguments: ["push", targetTag],
                environment: null,
                logLevel: LogLevel.Information,
                cancellationToken: cancellationToken);
        }

        string representativeTag = targetLocation.WithTag(step.ImageReferences[0].Tag);
        Descriptor descriptor = await orasService.GetDescriptorAsync(representativeTag, cancellationToken);

        return (CreatePushedManifest(step, targetLocation, descriptor.Digest), descriptor.Digest);
    }

    private static List<BuildStep> CreateBuildSteps(
        ManifestFile manifestFile,
        DependencyGraph dependencyGraph,
        IReadOnlyList<PlatformKey> orderedPlatformKeys,
        IReadOnlyDictionary<string, string> buildArgOverrides)
    {
        List<BuildStep> buildSteps = [];
        List<string> missingDockerfilePaths = [];

        foreach (PlatformKey platformKey in orderedPlatformKeys)
        {
            PlatformEntry platformEntry = dependencyGraph.Platforms[platformKey];
            string dockerfileFilePath = manifestFile.GetDockerfilePath(platformEntry.ImagePlatform);
            string? buildContextDirectoryPath = Path.GetDirectoryName(dockerfileFilePath);

            if (!File.Exists(dockerfileFilePath) || buildContextDirectoryPath is null)
            {
                missingDockerfilePaths.Add(dockerfileFilePath);
                continue;
            }

            buildSteps.Add(new BuildStep(
                Key: platformEntry.Key,
                Repo: platformEntry.Repo,
                Platform: platformEntry.ImagePlatform.Platform,
                SupportsBuildKit: SupportsBuildKit(platformEntry.ImagePlatform),
                DockerfileFilePath: dockerfileFilePath,
                BuildContextDirectoryPath: buildContextDirectoryPath,
                ImageReferences: [.. platformEntry.GetPlatformReferences()],
                BuildArgs: platformEntry.ImagePlatform.BuildArgs.WithOverrides(buildArgOverrides)));
        }

        if (missingDockerfilePaths.Count > 0)
        {
            throw new ImageBuilderConfigurationException($"""
                Missing Dockerfile(s):
                {string.Join(Environment.NewLine, missingDockerfilePaths.Distinct())}
                """);
        }

        return buildSteps;
    }

    private static void EnsureAllPlatformsHaveTags(IReadOnlyList<BuildStep> buildSteps)
    {
        PlatformKey[] untaggedKeys = buildSteps
            .Where(step => step.ImageReferences.Count == 0)
            .Select(step => step.Key)
            .ToArray();

        if (untaggedKeys.Length > 0)
        {
            throw new ImageBuilderConfigurationException($"""
                Cannot push images:
                {string.Join(Environment.NewLine, untaggedKeys.Select(key =>
                    $"Platform '{key}' has no tags. Pushing manifests by digest"
                    + " without a tag is not supported by the Docker CLI."))}
                """);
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
                string contextKey = FormatBuildKitContextKey(redirect.CanonicalReference);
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

    // Matches BuildKit's NamedContext lookup key:
    // strings.TrimSuffix(reference.FamiliarString(ParseNormalizedNamed(from)), ":latest")
    private static string FormatBuildKitContextKey(string imageReference)
    {
        ImageName normalized = ImageName.ParseNormalized(imageReference);

        string repositoryPart;
        if (normalized.Registry == DockerHelper.DockerHubRegistry)
        {
            if (normalized.Repo.StartsWith(LibraryRepoPrefix, StringComparison.Ordinal))
            {
                string unprefixedRepo = normalized.Repo[LibraryRepoPrefix.Length..];
                repositoryPart = unprefixedRepo.Contains('/') ? normalized.Repo : unprefixedRepo;
            }
            else
            {
                repositoryPart = normalized.Repo;
            }
        }
        else
        {
            repositoryPart = $"{normalized.Registry}/{normalized.Repo}";
        }

        string tagSuffix = string.IsNullOrEmpty(normalized.Tag) || normalized.Tag == "latest"
            ? string.Empty
            : $":{normalized.Tag}";
        string digestSuffix = string.IsNullOrEmpty(normalized.Digest)
            ? string.Empty
            : $"@{normalized.Digest}";

        return $"{repositoryPart}{tagSuffix}{digestSuffix}";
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
            ProcessTextOutput dockerVersionOutput = await RunDockerProcessAsync(
                arguments: ["version", "--format", "client={{.Client.Version}}, server={{.Server.Version}}"],
                environment: null,
                logLevel: LogLevel.Debug,
                cancellationToken: cancellationToken);
            string dockerVersion = dockerVersionOutput.ExitStatus.ExitCode == 0
                ? dockerVersionOutput.StandardOutput.Trim()
                : "unknown";

            ProcessTextOutput buildxVersionOutput = await RunDockerProcessAsync(
                arguments: ["buildx", "version"],
                environment: null,
                logLevel: LogLevel.Debug,
                cancellationToken: cancellationToken);
            string buildxVersion = buildxVersionOutput.ExitStatus.ExitCode == 0
                ? buildxVersionOutput.StandardOutput.Trim()
                : "unknown";

            return $"{dockerVersion}, buildx={buildxVersion}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return "unavailable";
        }
    }

    private async Task RunDockerCheckedAsync(
        string[] arguments,
        IReadOnlyDictionary<string, string>? environment,
        LogLevel logLevel,
        CancellationToken cancellationToken)
    {
        ProcessTextOutput processOutput = await RunDockerProcessAsync(
            arguments: arguments,
            environment: environment,
            logLevel: logLevel,
            cancellationToken: cancellationToken);

        if (processOutput.ExitStatus.ExitCode != 0)
        {
            throw new DockerCommandException(arguments, processOutput.ExitStatus.ExitCode);
        }
    }

    private Task<ProcessTextOutput> RunDockerProcessAsync(
        string[] arguments,
        IReadOnlyDictionary<string, string>? environment,
        LogLevel logLevel,
        CancellationToken cancellationToken)
    {
        string argumentsText = string.Join(' ', arguments);
        string environmentText = environment is null
            ? "[]"
            : $"[{string.Join(", ", environment.Select(pair => $"{pair.Key}={pair.Value}"))}]";

        logger.Log(logLevel, "Running: docker {Arguments} (env: {Environment})", argumentsText, environmentText);

        return processRunner.RunAsync(
            fileName: "docker",
            arguments: arguments,
            environment: environment,
            onOutputLine: line => Console.WriteLine(line.Content),
            cancellationToken: cancellationToken);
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

    private static ImageManifest CreatePushedManifest(
        BuildStep step,
        RepositoryLocation targetLocation,
        string digest) =>
        new()
        {
            Registry = targetLocation.Registry,
            Repository = targetLocation.Repository,
            Digest = digest,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Configuration;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;
using Microsoft.DotNet.ImageBuilder.Oras;
using Microsoft.Extensions.Options;
using OrasProject.Oras.Exceptions;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed class DockerImageBuilder(
    DockerCli dockerCli,
    IOrasService orasService,
    ICopyImageService copyImageService,
    ImageInfoMetadataService imageInfoMetadataService,
    IOptions<PublishConfiguration> publishConfigOptions,
    ILogger<DockerImageBuilder> logger)
{
    private sealed record BuildStep(
        PlatformKey Key,
        Repo Repo,
        string Platform,
        string DockerfileFilePath,
        string BuildContextDirectoryPath,
        IReadOnlyList<ImageReference> ImageReferences,
        IReadOnlyList<DockerfileBaseImage> BaseImages,
        IReadOnlyDictionary<string, string> EffectiveBuildArgs,
        bool NoCache,
        IReadOnlyList<string> DockerBuildOptions);

    private sealed class BuildRunState
    {
        private readonly Dictionary<string, string> _pulledPlatformByTag = [];

        public Dictionary<string, string> DigestsByReference { get; } = [];
        public HashSet<string> BuiltReferences { get; } = [];

        // A local Docker tag only holds one architecture at a time, so skip pulling only if the tag
        // was most recently pulled for this same platform.
        public bool IsPulledLocally(string reference, string platform) =>
            _pulledPlatformByTag.TryGetValue(reference, out string? pulledPlatform)
            && string.Equals(pulledPlatform, platform, StringComparison.OrdinalIgnoreCase);

        public void RecordLocalPull(string reference, string platform) =>
            _pulledPlatformByTag[reference] = platform;
    }

    public async Task<Dictionary<PlatformKey, ImageManifest>> BuildAsync(
        ManifestFile manifestFile,
        DependencyGraph dependencyGraph,
        IReadOnlyList<PlatformKey> orderedPlatformKeys,
        IReadOnlyDictionary<string, string> buildArgOverrides,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        RegistryTarget? registryTarget,
        RegistryTarget? pushTarget,
        CancellationToken cancellationToken)
    {
        string buildPlatform = await dockerCli.GetPlatformAsync(cancellationToken);

        List<BuildStep> buildSteps = CreateBuildSteps(
            manifestFile: manifestFile,
            dependencyGraph: dependencyGraph,
            orderedPlatformKeys: orderedPlatformKeys,
            buildArgOverrides: buildArgOverrides,
            buildPlatform: buildPlatform,
            noCache: noCache,
            dockerBuildOptions: dockerBuildOptions,
            isPushEnabled: pushTarget is not null);

        Dictionary<PlatformKey, ImageManifest> builtManifests = [];
        BuildRunState buildState = new();

        foreach (BuildStep buildStep in buildSteps)
        {
            IReadOnlyList<BaseImage> recordedBaseImages =
                pushTarget is not null
                    ? await PullBaseImagesAsync(
                        dependencyGraph: dependencyGraph,
                        step: buildStep,
                        buildState: buildState,
                        cancellationToken: cancellationToken)
                    : [];

            string[] targetTags = GetTargetTags(buildStep, pushTarget ?? registryTarget);
            string[] sourceRegistries = buildStep.BaseImages
                .Select(baseImage => ImageName.ParseNormalized(baseImage.BuildReference).Registry)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            await dockerCli.BuildAsync(
                platform: buildStep.Platform,
                dockerfileFilePath: buildStep.DockerfileFilePath,
                buildContextDirectoryPath: buildStep.BuildContextDirectoryPath,
                tags: targetTags,
                buildArgs: buildStep.EffectiveBuildArgs,
                noCache: buildStep.NoCache,
                extraOptions: buildStep.DockerBuildOptions,
                sourceRegistries: sourceRegistries,
                cancellationToken: cancellationToken);

            builtManifests[buildStep.Key] = pushTarget is not null
                ? await PushImageAndAttachMetadataAsync(
                    step: buildStep,
                    pushTarget: pushTarget,
                    targetTags: targetTags,
                    baseImages: recordedBaseImages,
                    buildState: buildState,
                    cancellationToken: cancellationToken)
                : CreateLocalManifest(buildStep, registryTarget);
        }

        return builtManifests;
    }

    private async Task<ImageManifest> PushImageAndAttachMetadataAsync(
        BuildStep step,
        RegistryTarget pushTarget,
        string[] targetTags,
        IReadOnlyList<BaseImage> baseImages,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        foreach (string targetTag in targetTags)
        {
            await dockerCli.PushAsync(targetTag, cancellationToken);
        }

        string representativeTag = targetTags[0];
        Descriptor descriptor = await orasService.GetDescriptorAsync(representativeTag, cancellationToken);

        foreach (string targetTag in targetTags)
        {
            string normalizedTargetTag = ImageName.Normalize(targetTag);
            buildState.BuiltReferences.Add(normalizedTargetTag);
            buildState.DigestsByReference[normalizedTargetTag] = descriptor.Digest;
        }

        RepositoryLocation targetLocation = pushTarget.GetRepositoryLocation(step.Repo);
        await imageInfoMetadataService.AttachAsync(
            digestReference: targetLocation.WithDigest(descriptor.Digest),
            imageInfo: new ImageInfo(baseImages),
            cancellationToken: cancellationToken);

        return new ImageManifest
        {
            Registry = targetLocation.Registry,
            Repository = targetLocation.Repository,
            Digest = descriptor.Digest,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };
    }

    private static ImageManifest CreateLocalManifest(BuildStep step, RegistryTarget? registryTarget)
    {
        string repository = registryTarget is not null
            ? registryTarget.GetRepositoryLocation(step.Repo).Repository
            : step.Repo.Name;

        return new ImageManifest
        {
            Registry = registryTarget?.Registry,
            Repository = repository,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };
    }

    private async Task<IReadOnlyList<BaseImage>> PullBaseImagesAsync(
        DependencyGraph dependencyGraph,
        BuildStep step,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        HashSet<string> internalImageReferences = GetInternalDependencyReferences(dependencyGraph, step.Key);
        Dictionary<string, string> digestsByCanonicalReference = [];

        foreach (DockerfileBaseImage baseImage in step.BaseImages)
        {
            bool isInternalImage = internalImageReferences.Contains(baseImage.CanonicalReference);
            string digest = await PrepareBaseImageAsync(
                baseImage: baseImage,
                isInternalImage: isInternalImage,
                buildState: buildState,
                cancellationToken: cancellationToken);

            digestsByCanonicalReference[baseImage.CanonicalReference] = digest;
        }

        return digestsByCanonicalReference
            .Select(pair => new BaseImage(Reference: pair.Key, Digest: pair.Value))
            .ToArray();
    }

    private async Task<string> PrepareBaseImageAsync(
        DockerfileBaseImage baseImage,
        bool isInternalImage,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        if (buildState.BuiltReferences.Contains(baseImage.BuildReference))
        {
            return buildState.DigestsByReference[baseImage.BuildReference];
        }

        ImageName destinationImage = ImageName.ParseNormalized(baseImage.BuildReference);
        string digest = await FetchOrImportDigestAsync(
            baseImage: baseImage,
            destinationImage: destinationImage,
            isInternalImage: isInternalImage,
            buildState: buildState,
            cancellationToken: cancellationToken);

        await PullLocallyIfNeededAsync(
            destinationImage: destinationImage,
            buildReference: baseImage.BuildReference,
            digest: digest,
            platform: baseImage.Platform,
            buildState: buildState,
            cancellationToken: cancellationToken);

        return digest;
    }

    private async Task<string> FetchOrImportDigestAsync(
        DockerfileBaseImage baseImage,
        ImageName destinationImage,
        bool isInternalImage,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        if (buildState.DigestsByReference.TryGetValue(baseImage.BuildReference, out string? cachedDigest))
        {
            return cachedDigest;
        }

        if (!string.IsNullOrEmpty(destinationImage.Digest))
        {
            buildState.DigestsByReference[baseImage.BuildReference] = destinationImage.Digest;
            return destinationImage.Digest;
        }

        bool isConfiguredAcr =
            publishConfigOptions.Value.FindRegistryAuthentication(destinationImage.Registry) is not null;

        if (baseImage.IsRedirected && isConfiguredAcr)
        {
            // For internal images (from this manifest), only copy from the canonical registry when
            // not already present in staging (e.g. a cached parent not rebuilt in this run).
            // For external images, always refresh the mirror from upstream.
            if (isInternalImage)
            {
                string? stagedDigest = await FindDigestAsync(baseImage.BuildReference, cancellationToken);
                if (stagedDigest is not null)
                {
                    buildState.DigestsByReference[baseImage.BuildReference] = stagedDigest;
                    return stagedDigest;
                }
            }

            await ImportBaseImageAsync(
                sourceReference: baseImage.CanonicalReference,
                destinationImage: destinationImage,
                copyReferrers: isInternalImage,
                cancellationToken: cancellationToken);
        }

        Descriptor descriptor = await orasService.GetDescriptorAsync(baseImage.BuildReference, cancellationToken);
        buildState.DigestsByReference[baseImage.BuildReference] = descriptor.Digest;
        return descriptor.Digest;
    }

    private async Task PullLocallyIfNeededAsync(
        ImageName destinationImage,
        string buildReference,
        string digest,
        string platform,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        if (buildState.IsPulledLocally(reference: buildReference, platform: platform))
        {
            return;
        }

        string pullReference = $"{destinationImage.Registry}/{destinationImage.Repo}@{digest}";
        await dockerCli.PullAsync(
            imageReference: pullReference,
            platform: platform,
            cancellationToken: cancellationToken);

        if (string.IsNullOrEmpty(destinationImage.Digest))
        {
            await dockerCli.TagAsync(
                sourceReference: pullReference,
                targetReference: buildReference,
                cancellationToken: cancellationToken);
        }

        buildState.RecordLocalPull(reference: buildReference, platform: platform);
    }

    private async Task ImportBaseImageAsync(
        string sourceReference,
        ImageName destinationImage,
        bool copyReferrers,
        CancellationToken cancellationToken)
    {
        ImageName parsedSource = ImageName.ParseNormalized(sourceReference);

        string srcTagName = !string.IsNullOrEmpty(parsedSource.Digest)
            ? $"{parsedSource.Repo}@{parsedSource.Digest}"
            : $"{parsedSource.Repo}:{parsedSource.Tag}";

        string destTagName = $"{destinationImage.Repo}:{destinationImage.Tag}";

        logger.LogInformation(
            "Importing base image '{SourceReference}' -> '{DestinationReference}'",
            sourceReference,
            destinationImage.ToString());

        await copyImageService.ImportImageAsync(
            destTagNames: [destTagName],
            destAcrName: destinationImage.Registry,
            srcTagName: srcTagName,
            copyReferrers: copyReferrers,
            cancellationToken: cancellationToken,
            srcRegistryName: parsedSource.Registry);
    }

    private async Task<string?> FindDigestAsync(string imageReference, CancellationToken cancellationToken)
    {
        try
        {
            Descriptor descriptor = await orasService.GetDescriptorAsync(imageReference, cancellationToken);
            return descriptor.Digest;
        }
        catch (Exception ex) when (ex is NotFoundException or HttpRequestException { StatusCode: HttpStatusCode.NotFound })
        {
            return null;
        }
    }

    private static HashSet<string> GetInternalDependencyReferences(
        DependencyGraph dependencyGraph,
        PlatformKey platformKey)
    {
        HashSet<string> references = [];
        foreach (PlatformKey dependencyKey in dependencyGraph.Dependencies[platformKey])
        {
            PlatformEntry parentEntry = dependencyGraph.Platforms[dependencyKey];
            foreach (ImageReference parentReference in parentEntry.GetPlatformReferences())
            {
                references.Add(ImageName.Normalize(parentReference.ToString()));
            }
        }

        return references;
    }

    private static string[] GetTargetTags(BuildStep step, RegistryTarget? registryTarget)
    {
        if (registryTarget is null)
        {
            return step.ImageReferences.Select(reference => reference.ToString()).ToArray();
        }

        RepositoryLocation targetLocation = registryTarget.GetRepositoryLocation(step.Repo);
        return step.ImageReferences
            .Select(reference => targetLocation.WithTag(reference.Tag))
            .ToArray();
    }

    private static List<BuildStep> CreateBuildSteps(
        ManifestFile manifestFile,
        DependencyGraph dependencyGraph,
        IReadOnlyList<PlatformKey> orderedPlatformKeys,
        IReadOnlyDictionary<string, string> buildArgOverrides,
        string buildPlatform,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        bool isPushEnabled)
    {
        List<BuildStep> buildSteps = [];
        List<string> errors = [];

        foreach (PlatformKey platformKey in orderedPlatformKeys)
        {
            PlatformEntry platformEntry = dependencyGraph.Platforms[platformKey];
            string dockerfileFilePath = manifestFile.GetDockerfilePath(platformEntry.ImagePlatform);
            string? buildContextDirectoryPath = Path.GetDirectoryName(dockerfileFilePath);

            ImageReference[] imageReferences = [.. platformEntry.GetPlatformReferences()];
            if (isPushEnabled && imageReferences.Length == 0)
            {
                errors.Add(
                    $"Platform '{platformEntry.Key}' has no tags. Pushing manifests by digest"
                    + " without a tag is not supported by the Docker CLI.");
            }

            if (!File.Exists(dockerfileFilePath) || buildContextDirectoryPath is null)
            {
                errors.Add($"Missing Dockerfile '{dockerfileFilePath}' for platform '{platformEntry.Key}'.");
                continue;
            }

            string dockerfileContent = File.ReadAllText(dockerfileFilePath);
            IReadOnlyDictionary<string, string> manifestBuildArgs = platformEntry.ImagePlatform.BuildArgs;
            Result<DockerfileBaseImage[], string[]> parseResult = DockerfileBaseImageParser.Parse(
                dockerfileContent: dockerfileContent,
                targetPlatform: platformEntry.ImagePlatform.Platform,
                manifestBuildArgs: manifestBuildArgs,
                cliBuildArgOverrides: buildArgOverrides,
                buildPlatform: buildPlatform);

            switch (parseResult)
            {
                case string[] parseErrors:
                    foreach (string parseError in parseErrors)
                    {
                        errors.Add($"Platform '{platformEntry.Key}' ('{dockerfileFilePath}'): {parseError}");
                    }

                    break;

                case DockerfileBaseImage[] baseImages:
                    buildSteps.Add(new BuildStep(
                        Key: platformEntry.Key,
                        Repo: platformEntry.Repo,
                        Platform: platformEntry.ImagePlatform.Platform,
                        DockerfileFilePath: dockerfileFilePath,
                        BuildContextDirectoryPath: buildContextDirectoryPath,
                        ImageReferences: imageReferences,
                        BaseImages: baseImages,
                        EffectiveBuildArgs: manifestBuildArgs.WithOverrides(buildArgOverrides),
                        NoCache: noCache,
                        DockerBuildOptions: dockerBuildOptions));
                    break;
            }
        }

        if (errors.Count > 0)
        {
            throw new ImageBuilderConfigurationException($"""
                Build validation failed:
                {string.Join(Environment.NewLine, errors.Distinct())}
                """);
        }

        return buildSteps;
    }
}

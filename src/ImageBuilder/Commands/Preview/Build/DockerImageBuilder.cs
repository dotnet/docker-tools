// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Configuration;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;
using Microsoft.DotNet.ImageBuilder.Oras;
using Microsoft.Extensions.Options;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

public sealed class DockerImageBuilder(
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

    private readonly record struct BuiltImage(string TargetTag, string Digest);

    private sealed class BuildRunState
    {
        private readonly Dictionary<string, string> _localPlatformByReference = [];

        public Dictionary<string, string> DigestsByReference { get; } = [];
        public Dictionary<string, BuiltImage> BuiltImagesByCanonicalReference { get; } = [];

        // A local Docker tag only holds one architecture at a time, so skip pulling or tagging only
        // if the reference was most recently prepared for this same platform.
        public bool IsAvailableLocally(string reference, string platform) =>
            _localPlatformByReference.TryGetValue(reference, out string? localPlatform)
            && string.Equals(localPlatform, platform, StringComparison.OrdinalIgnoreCase);

        public void RecordLocalAvailability(string reference, string platform) =>
            _localPlatformByReference[reference] = platform;
    }

    public async Task<Dictionary<PlatformKey, ImageManifest>> BuildAsync(
        ManifestFile manifestFile,
        DependencyGraph dependencyGraph,
        IReadOnlyList<PlatformKey> orderedPlatformKeys,
        string buildPlatform,
        IReadOnlyDictionary<string, string> buildArgOverrides,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        RegistryTarget? pushTarget,
        MirrorRegistry? mirrorRegistry = null,
        CancellationToken cancellationToken = default)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        string? manifestRegistry = RegistryTarget.GetManifestRegistry(manifestFile.Manifest);

        List<BuildStep> buildSteps = CreateBuildSteps(
            manifestFile: manifestFile,
            dependencyGraph: dependencyGraph,
            orderedPlatformKeys: orderedPlatformKeys,
            buildArgOverrides: buildArgOverrides,
            buildPlatform: buildPlatform,
            manifestRegistry: manifestRegistry,
            mirrorRegistry: mirrorRegistry,
            noCache: noCache,
            dockerBuildOptions: dockerBuildOptions,
            isPushEnabled: pushTarget is not null);

        ParentImageReferenceMap? parentReferenceMap = pushTarget is not null
            ? new ParentImageReferenceMap(dependencyGraph, pushTarget)
            : null;

        Dictionary<PlatformKey, ImageManifest> builtManifests = [];
        BuildRunState buildState = new();

        logger.LogInformation(
            "Planned to build {ImageCount} images: {PlatformKeys}",
            buildSteps.Count,
            buildSteps.Select(buildStep => buildStep.Key.ToString()).ToArray());

        foreach ((int stepIndex, BuildStep buildStep) in buildSteps.Index())
        {
            logger.LogInformation(
                "Building image {ImageNumber}/{ImageCount}: {PlatformKey}",
                stepIndex + 1,
                buildSteps.Count,
                buildStep.Key);

            IReadOnlyList<BaseImage> recordedBaseImages = [];
            if (parentReferenceMap is not null)
            {
                recordedBaseImages = await PrepareBaseImagesForPushAsync(
                    parentReferenceMap: parentReferenceMap,
                    manifestRegistry: manifestRegistry,
                    mirrorRegistry: mirrorRegistry,
                    step: buildStep,
                    buildState: buildState,
                    cancellationToken: cancellationToken);
            }
            else if (mirrorRegistry is not null)
            {
                await PrepareMirroredBaseImagesAsync(
                    dependencyGraph: dependencyGraph,
                    manifestRegistry: manifestRegistry,
                    mirrorRegistry: mirrorRegistry,
                    step: buildStep,
                    buildState: buildState,
                    cancellationToken: cancellationToken);
            }

            string[] targetTags = GetTargetTags(buildStep, pushTarget);
            string[] sourceRegistries = buildStep.BaseImages
                .Select(baseImage => ImageName.ParseNormalized(baseImage.Reference).Registry)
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
                : new ImageManifest
                {
                    Repository = buildStep.Repo.Name,
                    Tags = buildStep.ImageReferences.Select(reference => reference.Tag).ToArray()
                };
        }

        logger.LogInformation(
            "Finished building {ImageCount} images in {ElapsedSeconds:0.0}s",
            buildSteps.Count,
            Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds);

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

        RepositoryLocation targetLocation = pushTarget.GetRepositoryLocation(step.Repo);
        foreach (ImageReference imageReference in step.ImageReferences)
        {
            string targetTag = targetLocation.WithTag(imageReference.Tag);
            string canonicalReference = ImageName.Normalize(imageReference.ToString());
            buildState.BuiltImagesByCanonicalReference[canonicalReference] =
                new BuiltImage(TargetTag: targetTag, Digest: descriptor.Digest);
        }

        string digestReference = targetLocation.WithDigest(descriptor.Digest);
        ImageInfoAttachResult attachResult = await imageInfoMetadataService.AttachAsync(
            digestReference: digestReference,
            imageInfo: new ImageInfo(baseImages),
            cancellationToken: cancellationToken);

        string imageInfoStatus = attachResult switch
        {
            ImageInfoAttached => "attached",
            ImageInfoUpToDate => "already up to date",
            PublishedImageNotFound => throw new InvalidOperationException(
                $"Pushed image '{digestReference}' was not found when attaching image info."),
            InvalidImageInfo invalidImageInfo => throw new InvalidOperationException(
                $"Existing image info on pushed image '{digestReference}' is invalid: {invalidImageInfo.Reason}"),
        };

        logger.LogInformation("Image info for {Reference} {ImageInfoStatus}", digestReference, imageInfoStatus);

        return new ImageManifest
        {
            Registry = targetLocation.Registry,
            Repository = targetLocation.Repository,
            Digest = descriptor.Digest,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };
    }

    private async Task<IReadOnlyList<BaseImage>> PrepareBaseImagesForPushAsync(
        ParentImageReferenceMap parentReferenceMap,
        string? manifestRegistry,
        MirrorRegistry? mirrorRegistry,
        BuildStep step,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> digestsByCanonicalReference = [];

        foreach (DockerfileBaseImage baseImage in step.BaseImages)
        {
            string digest = await PrepareBaseImageAsync(
                parentReferenceMap: parentReferenceMap,
                manifestRegistry: manifestRegistry,
                mirrorRegistry: mirrorRegistry,
                platformKey: step.Key,
                baseImage: baseImage,
                buildState: buildState,
                cancellationToken: cancellationToken);

            digestsByCanonicalReference[baseImage.Reference] = digest;
        }

        return digestsByCanonicalReference
            .Select(pair => new BaseImage(Reference: pair.Key, Digest: pair.Value))
            .ToArray();
    }

    private async Task PrepareMirroredBaseImagesAsync(
        DependencyGraph dependencyGraph,
        string? manifestRegistry,
        MirrorRegistry mirrorRegistry,
        BuildStep step,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        HashSet<string> internalParentReferences =
            ParentImageReferenceMap.GetCanonicalParentReferences(dependencyGraph, step.Key);

        foreach (DockerfileBaseImage baseImage in step.BaseImages)
        {
            if (internalParentReferences.Contains(baseImage.Reference))
            {
                continue;
            }

            if (mirrorRegistry.TryGetMirroredReference(
                canonicalReference: baseImage.Reference,
                manifestRegistry: manifestRegistry,
                out string? mirroredReference))
            {
                await PrepareExternalMirroredBaseImageAsync(
                    baseImage: baseImage,
                    mirroredReference: mirroredReference,
                    buildState: buildState,
                    cancellationToken: cancellationToken);
            }
        }
    }

    private async Task<string> PrepareBaseImageAsync(
        ParentImageReferenceMap parentReferenceMap,
        string? manifestRegistry,
        MirrorRegistry? mirrorRegistry,
        PlatformKey platformKey,
        DockerfileBaseImage baseImage,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        if (parentReferenceMap.TryMapCanonicalToTarget(
            platformKey: platformKey,
            canonicalReference: baseImage.Reference,
            out string? stagingReference))
        {
            return await PrepareInternalBaseImageAsync(
                baseImage: baseImage,
                stagingReference: stagingReference,
                buildState: buildState,
                cancellationToken: cancellationToken);
        }

        if (mirrorRegistry is not null)
        {
            if (mirrorRegistry.TryGetMirroredReference(
                canonicalReference: baseImage.Reference,
                manifestRegistry: manifestRegistry,
                out string? mirroredReference))
            {
                return await PrepareExternalMirroredBaseImageAsync(
                    baseImage: baseImage,
                    mirroredReference: mirroredReference,
                    buildState: buildState,
                    cancellationToken: cancellationToken);
            }
        }

        return await PrepareExternalDirectBaseImageAsync(
            baseImage: baseImage,
            buildState: buildState,
            cancellationToken: cancellationToken);
    }

    private async Task<string> PrepareInternalBaseImageAsync(
        DockerfileBaseImage baseImage,
        string stagingReference,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        if (buildState.BuiltImagesByCanonicalReference
            .TryGetValue(baseImage.Reference, out BuiltImage builtParent))
        {
            if (!buildState.IsAvailableLocally(reference: baseImage.Reference, platform: baseImage.Platform))
            {
                await dockerCli.TagAsync(
                    sourceReference: builtParent.TargetTag,
                    targetReference: baseImage.Reference,
                    cancellationToken: cancellationToken);
                buildState.RecordLocalAvailability(reference: baseImage.Reference, platform: baseImage.Platform);
            }

            return builtParent.Digest;
        }

        ImageName stagingImage = ImageName.ParseNormalized(stagingReference);
        string? stagingDigest = await GetOrImportStagingParentDigestAsync(
            canonicalReference: baseImage.Reference,
            stagingReference: stagingReference,
            stagingImage: stagingImage,
            buildState: buildState,
            cancellationToken: cancellationToken);

        if (stagingDigest is null)
        {
            return await PrepareExternalDirectBaseImageAsync(
                baseImage: baseImage,
                buildState: buildState,
                cancellationToken: cancellationToken);
        }

        await PullAndTagLocallyIfNeededAsync(
            sourceImage: stagingImage,
            localTag: baseImage.Reference,
            digest: stagingDigest,
            platform: baseImage.Platform,
            buildState: buildState,
            cancellationToken: cancellationToken);

        return stagingDigest;
    }

    private async Task<string?> GetOrImportStagingParentDigestAsync(
        string canonicalReference,
        string stagingReference,
        ImageName stagingImage,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        if (buildState.DigestsByReference.TryGetValue(stagingReference, out string? cachedDigest))
        {
            return cachedDigest;
        }

        string? existingStagingDigest = await FindDigestAsync(stagingReference, cancellationToken);
        if (existingStagingDigest is not null)
        {
            buildState.DigestsByReference[stagingReference] = existingStagingDigest;
            return existingStagingDigest;
        }

        if (!IsConfiguredAcr(stagingImage.Registry))
        {
            return null;
        }

        await ImportBaseImageAsync(
            sourceReference: canonicalReference,
            destinationImage: stagingImage,
            copyReferrers: true,
            cancellationToken: cancellationToken);

        Descriptor descriptor = await orasService.GetDescriptorAsync(stagingReference, cancellationToken);
        buildState.DigestsByReference[stagingReference] = descriptor.Digest;
        return descriptor.Digest;
    }

    private async Task<string> PrepareExternalMirroredBaseImageAsync(
        DockerfileBaseImage baseImage,
        string mirroredReference,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        ImageName mirroredImage = ImageName.ParseNormalized(mirroredReference);

        if (!buildState.DigestsByReference.TryGetValue(mirroredReference, out string? digest))
        {
            if (IsConfiguredAcr(mirroredImage.Registry))
            {
                await ImportBaseImageAsync(
                    sourceReference: baseImage.Reference,
                    destinationImage: mirroredImage,
                    copyReferrers: false,
                    cancellationToken: cancellationToken);
            }

            Descriptor descriptor = await orasService.GetDescriptorAsync(mirroredReference, cancellationToken);
            digest = descriptor.Digest;
            buildState.DigestsByReference[mirroredReference] = digest;
        }

        await PullAndTagLocallyIfNeededAsync(
            sourceImage: mirroredImage,
            localTag: baseImage.Reference,
            digest: digest,
            platform: baseImage.Platform,
            buildState: buildState,
            cancellationToken: cancellationToken);

        return digest;
    }

    private async Task<string> PrepareExternalDirectBaseImageAsync(
        DockerfileBaseImage baseImage,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        ImageName canonicalImage = ImageName.ParseNormalized(baseImage.Reference);

        if (!buildState.DigestsByReference.TryGetValue(baseImage.Reference, out string? digest))
        {
            if (!string.IsNullOrEmpty(canonicalImage.Digest))
            {
                digest = canonicalImage.Digest;
            }
            else
            {
                Descriptor descriptor = await orasService.GetDescriptorAsync(baseImage.Reference, cancellationToken);
                digest = descriptor.Digest;
            }

            buildState.DigestsByReference[baseImage.Reference] = digest;
        }

        string? localTag = string.IsNullOrEmpty(canonicalImage.Digest)
            ? baseImage.Reference
            : null;

        await PullAndTagLocallyIfNeededAsync(
            sourceImage: canonicalImage,
            localTag: localTag,
            digest: digest,
            platform: baseImage.Platform,
            buildState: buildState,
            cancellationToken: cancellationToken);

        return digest;
    }

    private async Task PullAndTagLocallyIfNeededAsync(
        ImageName sourceImage,
        string? localTag,
        string digest,
        string platform,
        BuildRunState buildState,
        CancellationToken cancellationToken)
    {
        string pullReference = $"{sourceImage.Registry}/{sourceImage.Repo}@{digest}";
        string localAvailabilityKey = localTag ?? pullReference;

        if (buildState.IsAvailableLocally(reference: localAvailabilityKey, platform: platform))
        {
            return;
        }

        await dockerCli.PullAsync(
            imageReference: pullReference,
            platform: platform,
            cancellationToken: cancellationToken);

        if (localTag is not null)
        {
            await dockerCli.TagAsync(
                sourceReference: pullReference,
                targetReference: localTag,
                cancellationToken: cancellationToken);
        }

        buildState.RecordLocalAvailability(reference: localAvailabilityKey, platform: platform);
    }

    private async Task ImportBaseImageAsync(
        string sourceReference,
        ImageName destinationImage,
        bool copyReferrers,
        CancellationToken cancellationToken)
    {
        ImageName sourceImage = ImageName.ParseNormalized(sourceReference);

        string srcTagName = !string.IsNullOrEmpty(sourceImage.Digest)
            ? $"{sourceImage.Repo}@{sourceImage.Digest}"
            : $"{sourceImage.Repo}:{sourceImage.Tag}";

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
            srcRegistryName: sourceImage.Registry);
    }

    private bool IsConfiguredAcr(string registry)
    {
        RegistryAuthentication? registryAuth = publishConfigOptions.Value.FindRegistryAuthentication(registry);
        return registryAuth is not null
            && !string.IsNullOrWhiteSpace(registryAuth.Subscription)
            && !string.IsNullOrWhiteSpace(registryAuth.ResourceGroup)
            && registryAuth.ServiceConnection is not null;
    }

    private async Task<string?> FindDigestAsync(string imageReference, CancellationToken cancellationToken)
    {
        try
        {
            Descriptor descriptor = await orasService.GetDescriptorAsync(imageReference, cancellationToken);
            return descriptor.Digest;
        }
        catch (Exception ex) when (ex.IsNotFound)
        {
            return null;
        }
    }

    private static string[] GetTargetTags(BuildStep step, RegistryTarget? pushTarget)
    {
        if (pushTarget is null)
        {
            return step.ImageReferences.Select(reference => reference.ToString()).ToArray();
        }

        RepositoryLocation targetLocation = pushTarget.GetRepositoryLocation(step.Repo);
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
        string? manifestRegistry,
        MirrorRegistry? mirrorRegistry,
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
            IReadOnlyDictionary<string, string> effectiveBuildArgs =
                platformEntry.ImagePlatform.BuildArgs.WithOverrides(buildArgOverrides);

            Result<DockerfileBaseImage[], BaseImageParseError> parseResult = DockerfileBaseImageParser.Parse(
                dockerfileContent: dockerfileContent,
                targetPlatform: platformEntry.ImagePlatform.Platform,
                buildArgs: effectiveBuildArgs,
                buildPlatform: buildPlatform);

            switch (parseResult)
            {
                case BaseImageParseError parseError:
                    foreach (string error in parseError.Errors)
                    {
                        errors.Add($"Platform '{platformEntry.Key}' ('{dockerfileFilePath}'): {error}");
                    }

                    break;

                case DockerfileBaseImage[] baseImages:
                    if (isPushEnabled || mirrorRegistry is not null)
                    {
                        ValidateBaseImagePlatforms(
                            platformKey: platformEntry.Key,
                            dockerfileFilePath: dockerfileFilePath,
                            baseImages: baseImages,
                            errors: errors);
                    }

                    if (mirrorRegistry is not null)
                    {
                        ValidateMirroredBaseImages(
                            dependencyGraph: dependencyGraph,
                            platformKey: platformEntry.Key,
                            dockerfileFilePath: dockerfileFilePath,
                            baseImages: baseImages,
                            manifestRegistry: manifestRegistry,
                            mirrorRegistry: mirrorRegistry,
                            errors: errors);
                    }

                    buildSteps.Add(new BuildStep(
                        Key: platformEntry.Key,
                        Repo: platformEntry.Repo,
                        Platform: platformEntry.ImagePlatform.Platform,
                        DockerfileFilePath: dockerfileFilePath,
                        BuildContextDirectoryPath: buildContextDirectoryPath,
                        ImageReferences: imageReferences,
                        BaseImages: baseImages,
                        EffectiveBuildArgs: effectiveBuildArgs,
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

    private static void ValidateBaseImagePlatforms(
        PlatformKey platformKey,
        string dockerfileFilePath,
        DockerfileBaseImage[] baseImages,
        List<string> errors)
    {
        IEnumerable<IGrouping<string, DockerfileBaseImage>> groupsByReference =
            baseImages.GroupBy(baseImage => baseImage.Reference);

        foreach (IGrouping<string, DockerfileBaseImage> group in groupsByReference)
        {
            ImageName imageName = ImageName.ParseNormalized(group.Key);
            if (!string.IsNullOrEmpty(imageName.Digest))
            {
                continue;
            }

            string[] platforms = group
                .Select(baseImage => baseImage.Platform)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (platforms.Length > 1)
            {
                string platformList = string.Join(", ", platforms);
                errors.Add(
                    $"Platform '{platformKey}' ('{dockerfileFilePath}'): "
                    + $"Base image '{group.Key}' is referenced for multiple platforms ({platformList}) "
                    + "in the same Dockerfile, which is not supported with local tag-based pulls.");
            }
        }
    }

    private static void ValidateMirroredBaseImages(
        DependencyGraph dependencyGraph,
        PlatformKey platformKey,
        string dockerfileFilePath,
        DockerfileBaseImage[] baseImages,
        string? manifestRegistry,
        MirrorRegistry mirrorRegistry,
        List<string> errors)
    {
        HashSet<string> internalParentReferences =
            ParentImageReferenceMap.GetCanonicalParentReferences(dependencyGraph, platformKey);

        foreach (DockerfileBaseImage baseImage in baseImages)
        {
            if (internalParentReferences.Contains(baseImage.Reference))
            {
                continue;
            }

            bool isMirrored = mirrorRegistry.TryGetMirroredReference(
                canonicalReference: baseImage.Reference,
                manifestRegistry: manifestRegistry,
                out _);

            if (!isMirrored)
            {
                continue;
            }

            ImageName canonicalImage = ImageName.ParseNormalized(baseImage.Reference);
            if (!string.IsNullOrEmpty(canonicalImage.Digest))
            {
                errors.Add(
                    $"Platform '{platformKey}' ('{dockerfileFilePath}'): "
                    + $"Digest-pinned base image '{baseImage.Reference}' cannot be redirected through "
                    + $"mirror registry '{mirrorRegistry.Prefix}'. Use a tagged base image reference "
                    + "or omit --mirror-registry.");
            }
        }
    }
}

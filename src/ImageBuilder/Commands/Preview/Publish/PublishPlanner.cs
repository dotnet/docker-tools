// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal static class PublishPlanner
{
    public static PublishPlan CreatePlan(
        Manifest manifest,
        ImageArtifactDetails artifactDetails,
        RegistryTarget registryTarget)
    {
        ManifestLookup lookup = new(manifest);
        List<string> errors = [];

        Dictionary<PlatformKey, StagedImageManifest> stagedImageManifestsByKey = [];
        foreach (KeyValuePair<string, ImageManifest> entry in artifactDetails.Manifests)
        {
            StagedImageManifest? stagedImageManifest =
                TryPlanStagedImageManifest(entry, lookup, registryTarget, errors);
            if (stagedImageManifest is not null)
            {
                stagedImageManifestsByKey[stagedImageManifest.Key] = stagedImageManifest;
            }
        }

        if (errors.Count > 0)
        {
            throw CreateInvalidInputsException(errors);
        }

        ImageEntry[] pendingImageIndexCandidates =
            FindPendingImageIndexCandidates(manifest, stagedImageManifestsByKey).ToArray();
        HashSet<ImageKey> pendingImageIndexKeys =
            pendingImageIndexCandidates.Select(entry => entry.Key).ToHashSet();

        List<PendingImageIndex> pendingImageIndexes = [];
        foreach (ImageEntry imageEntry in pendingImageIndexCandidates)
        {
            PendingImageIndex? pendingImageIndex =
                TryPlanPendingImageIndex(imageEntry, stagedImageManifestsByKey, registryTarget, errors);
            if (pendingImageIndex is not null)
            {
                pendingImageIndexes.Add(pendingImageIndex);
            }
        }

        List<StagedImageIndex> stagedImageIndexes = [];
        foreach (KeyValuePair<string, ImageIndex> entry in artifactDetails.Indexes)
        {
            StagedImageIndex? stagedImageIndex =
                TryPlanStagedImageIndex(entry, lookup, pendingImageIndexKeys, registryTarget, errors);
            if (stagedImageIndex is not null)
            {
                stagedImageIndexes.Add(stagedImageIndex);
            }
        }

        if (errors.Count > 0)
        {
            throw CreateInvalidInputsException(errors);
        }

        return new PublishPlan(
            StagedImageManifests: OrderByManifest(manifest, stagedImageManifestsByKey),
            PendingImageIndexes: pendingImageIndexes,
            StagedImageIndexes: stagedImageIndexes);
    }

    private static ImageBuilderConfigurationException CreateInvalidInputsException(List<string> errors) =>
        new($"""
            Invalid publish inputs ({errors.Count} issue(s)):
            {string.Join(Environment.NewLine, errors.Select(error => $"- {error}"))}
            """);

    private static StagedImageManifest? TryPlanStagedImageManifest(
        KeyValuePair<string, ImageManifest> entry,
        ManifestLookup lookup,
        RegistryTarget registryTarget,
        List<string> errors)
    {
        if (!PlatformKey.TryParse(entry.Key, out PlatformKey platformKey))
        {
            errors.Add($"'{entry.Key}' is not a valid platform key (expected '{PlatformKey.Format}').");
            return null;
        }

        if (!lookup.TryFindPlatform(platformKey, out PlatformEntry? platformEntry))
        {
            errors.Add($"Platform '{platformKey}' is not defined in the manifest.");
            return null;
        }

        ValidatedSource? validatedSource = TryValidateSource(
            platformEntry.Key,
            registry: entry.Value.Registry,
            repository: entry.Value.Repository,
            digest: entry.Value.Digest,
            errors: errors);
        if (validatedSource is null)
        {
            return null;
        }

        StagedImageManifest stagedImageManifest = new(
            Key: platformEntry.Key,
            Source: validatedSource.Location,
            Destination: registryTarget.GetRepositoryLocation(platformEntry.Repo),
            Digest: validatedSource.Digest,
            Tags: entry.Value.Tags);

        if (!stagedImageManifest.IsAlreadyAtDestination && stagedImageManifest.Tags.Count == 0)
        {
            errors.Add($"{((ArtifactKey)stagedImageManifest.Key).Describe()} has no tags to copy to '{stagedImageManifest.Destination}'.");
            return null;
        }

        return stagedImageManifest;
    }

    private static IEnumerable<ImageEntry> FindPendingImageIndexCandidates(
        Manifest manifest,
        Dictionary<PlatformKey, StagedImageManifest> stagedImageManifestsByKey) =>
        manifest.GetAllImageEntries().Where(imageEntry =>
            imageEntry.Image.SharedTags.Length > 0
            && imageEntry.GetPlatformEntries().Any(platformEntry => stagedImageManifestsByKey.ContainsKey(platformEntry.Key)));

    private static PendingImageIndex? TryPlanPendingImageIndex(
        ImageEntry imageEntry,
        Dictionary<PlatformKey, StagedImageManifest> stagedImageManifestsByKey,
        RegistryTarget registryTarget,
        List<string> errors)
    {
        PlatformKey[] declaredKeys = imageEntry.GetPlatformEntries().Select(entry => entry.Key).ToArray();
        PlatformKey[] missingPlatformKeys = declaredKeys.Where(key => !stagedImageManifestsByKey.ContainsKey(key)).ToArray();

        if (missingPlatformKeys.Length > 0)
        {
            errors.Add($"Image '{imageEntry.Key}' is missing expected platform(s) required for its shared tags: {string.Join(", ", missingPlatformKeys)}.");
            return null;
        }

        StagedImageManifest[] stagedImageManifests = declaredKeys.Select(key => stagedImageManifestsByKey[key]).ToArray();
        RepositoryLocation[] distinctSources = stagedImageManifests
            .Select(stagedImageManifest => stagedImageManifest.Source)
            .Distinct()
            .ToArray();

        if (distinctSources.Length != 1)
        {
            errors.Add($"Image '{imageEntry.Key}' has platforms across multiple source repositories ({string.Join(", ", distinctSources)}); all platforms of an image index must share one source repository.");
            return null;
        }

        return new PendingImageIndex(
            Key: imageEntry.Key,
            Staging: distinctSources[0],
            Destination: registryTarget.GetRepositoryLocation(imageEntry.Repo),
            ManifestDigests: stagedImageManifests.Select(stagedImageManifest => stagedImageManifest.Digest).ToArray(),
            Tags: imageEntry.Image.SharedTags);
    }

    private static StagedImageIndex? TryPlanStagedImageIndex(
        KeyValuePair<string, ImageIndex> entry,
        ManifestLookup lookup,
        HashSet<ImageKey> pendingImageIndexKeys,
        RegistryTarget registryTarget,
        List<string> errors)
    {
        if (!ImageKey.TryParse(entry.Key, out ImageKey imageKey))
        {
            errors.Add($"'{entry.Key}' is not a valid image key (expected '{ImageKey.Format}').");
            return null;
        }

        if (!lookup.TryFindImage(imageKey, out ImageEntry? imageEntry))
        {
            errors.Add($"Image '{imageKey}' is not defined in the manifest.");
            return null;
        }

        if (pendingImageIndexKeys.Contains(imageEntry.Key))
        {
            errors.Add($"Image '{imageEntry.Key}' has both built platforms and a pre-existing image index in the input artifacts.");
            return null;
        }

        ValidatedSource? validatedSource = TryValidateSource(
            imageEntry.Key,
            registry: entry.Value.Registry,
            repository: entry.Value.Repository,
            digest: entry.Value.Digest,
            errors: errors);
        if (validatedSource is null)
        {
            return null;
        }

        StagedImageIndex stagedImageIndex = new(
            Key: imageEntry.Key,
            Source: validatedSource.Location,
            Destination: registryTarget.GetRepositoryLocation(imageEntry.Repo),
            Digest: validatedSource.Digest,
            Tags: entry.Value.Tags,
            ManifestDigests: entry.Value.Manifests);

        if (!stagedImageIndex.IsAlreadyAtDestination && stagedImageIndex.Tags.Count == 0)
        {
            errors.Add($"{((ArtifactKey)stagedImageIndex.Key).Describe()} has no tags to copy to '{stagedImageIndex.Destination}'.");
            return null;
        }

        return stagedImageIndex;
    }

    private static ValidatedSource? TryValidateSource(
        ArtifactKey key,
        string? registry,
        string repository,
        string? digest,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(registry))
        {
            errors.Add($"{key.Describe()} has no source registry (was it pushed?).");
            return null;
        }

        if (string.IsNullOrWhiteSpace(digest))
        {
            errors.Add($"{key.Describe()} has no digest (was it pushed?).");
            return null;
        }

        return new ValidatedSource(
            new RepositoryLocation(registry: registry, repository: repository),
            digest);
    }

    private static StagedImageManifest[] OrderByManifest(
        Manifest manifest,
        Dictionary<PlatformKey, StagedImageManifest> stagedImageManifestsByKey) =>
        manifest
            .GetAllPlatformEntries()
            .Where(entry => stagedImageManifestsByKey.ContainsKey(entry.Key))
            .Select(entry => stagedImageManifestsByKey[entry.Key])
            .ToArray();

    private sealed record ValidatedSource(RepositoryLocation Location, string Digest);

    private sealed class ManifestLookup(Manifest manifest)
    {
        private readonly Dictionary<PlatformKey, PlatformEntry> _platforms =
            manifest.GetAllPlatformEntries().ToDictionary(entry => entry.Key);

        private readonly Dictionary<ImageKey, ImageEntry> _images =
            manifest.GetAllImageEntries().ToDictionary(entry => entry.Key);

        public bool TryFindPlatform(PlatformKey key, [NotNullWhen(true)] out PlatformEntry? entry) =>
            _platforms.TryGetValue(key, out entry);

        public bool TryFindImage(ImageKey key, [NotNullWhen(true)] out ImageEntry? entry) =>
            _images.TryGetValue(key, out entry);
    }
}

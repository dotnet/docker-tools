// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal interface IStagedArtifact
{
    ArtifactKey Key { get; }

    RepositoryLocation Source { get; }

    RepositoryLocation Destination { get; }

    string Digest { get; }

    IReadOnlyList<string> Tags { get; }
}

internal static class StagedArtifactExtensions
{
    extension(IStagedArtifact stagedArtifact)
    {
        public bool IsAlreadyAtDestination => stagedArtifact.Source == stagedArtifact.Destination;
    }
}

internal sealed record StagedImageManifest(
    PlatformKey Key,
    RepositoryLocation Source,
    RepositoryLocation Destination,
    string Digest,
    IReadOnlyList<string> Tags) : IStagedArtifact
{
    ArtifactKey IStagedArtifact.Key => Key;

    public ImageManifest ToImageManifest() => new()
    {
        Registry = Destination.Registry,
        Repository = Destination.Repository,
        Digest = Digest,
        Tags = Tags.ToArray(),
    };
}

internal sealed record PendingImageIndex(
    ImageKey Key,
    RepositoryLocation Staging,
    RepositoryLocation Destination,
    IReadOnlyList<string> ManifestDigests,
    IReadOnlyList<string> Tags);

internal sealed record StagedImageIndex(
    ImageKey Key,
    RepositoryLocation Source,
    RepositoryLocation Destination,
    string Digest,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> ManifestDigests) : IStagedArtifact
{
    ArtifactKey IStagedArtifact.Key => Key;

    public static StagedImageIndex FromPending(PendingImageIndex pending, string digest) =>
        new(
            Key: pending.Key,
            Source: pending.Staging,
            Destination: pending.Destination,
            Digest: digest,
            Tags: pending.Tags,
            ManifestDigests: pending.ManifestDigests);

    public ImageIndex ToImageIndex() => new()
    {
        Registry = Destination.Registry,
        Repository = Destination.Repository,
        Digest = Digest,
        Tags = Tags.ToArray(),
        Manifests = ManifestDigests.ToArray(),
    };
}

internal sealed record PublishPlan(
    IReadOnlyList<StagedImageManifest> StagedImageManifests,
    IReadOnlyList<PendingImageIndex> PendingImageIndexes,
    IReadOnlyList<StagedImageIndex> StagedImageIndexes)
{
    public static PublishPlan Create(
        Manifest manifest,
        ImageArtifactDetails artifactDetails,
        RegistryTarget registryTarget)
    {
        Dictionary<PlatformKey, PlatformEntry> platformsByKey =
            manifest.GetAllPlatformEntries().ToDictionary(entry => entry.Key);
        Dictionary<ImageKey, ImageEntry> imagesByKey =
            manifest.GetAllImageEntries().ToDictionary(entry => entry.Key);

        List<string> errors = [];

        Dictionary<PlatformKey, StagedImageManifest> stagedImageManifestsByKey = [];
        foreach (KeyValuePair<string, ImageManifest> entry in artifactDetails.Manifests)
        {
            StagedImageManifest? stagedImageManifest =
                TryPlanStagedImageManifest(entry, platformsByKey, registryTarget, errors);
            if (stagedImageManifest is not null)
            {
                stagedImageManifestsByKey[stagedImageManifest.Key] = stagedImageManifest;
            }
        }

        List<PendingImageIndex> pendingImageIndexes = [];
        HashSet<ImageKey> pendingImageIndexKeys = [];

        // Only plan pending image indexes when all input manifests are valid so invalid manifests
        // do not trigger cascading missing-platform errors.
        if (errors.Count == 0)
        {
            foreach (ImageEntry imageEntry in imagesByKey.Values)
            {
                if (imageEntry.Image.SharedTags.Length == 0
                    || !imageEntry.GetPlatformEntries().Any(platformEntry => stagedImageManifestsByKey.ContainsKey(platformEntry.Key)))
                {
                    continue;
                }

                pendingImageIndexKeys.Add(imageEntry.Key);

                PendingImageIndex? pendingImageIndex =
                    TryPlanPendingImageIndex(imageEntry, stagedImageManifestsByKey, registryTarget, errors);
                if (pendingImageIndex is not null)
                {
                    pendingImageIndexes.Add(pendingImageIndex);
                }
            }
        }

        List<StagedImageIndex> stagedImageIndexes = [];
        foreach (KeyValuePair<string, ImageIndex> entry in artifactDetails.Indexes)
        {
            StagedImageIndex? stagedImageIndex =
                TryPlanStagedImageIndex(entry, imagesByKey, pendingImageIndexKeys, registryTarget, errors);
            if (stagedImageIndex is not null)
            {
                stagedImageIndexes.Add(stagedImageIndex);
            }
        }

        if (errors.Count > 0)
        {
            throw new ImageBuilderConfigurationException($"""
                Invalid publish inputs ({errors.Count} issue(s)):
                {string.Join(Environment.NewLine, errors.Select(error => $"- {error}"))}
                """);
        }

        StagedImageManifest[] orderedStagedImageManifests = platformsByKey.Keys
            .Where(stagedImageManifestsByKey.ContainsKey)
            .Select(key => stagedImageManifestsByKey[key])
            .ToArray();

        return new PublishPlan(
            StagedImageManifests: orderedStagedImageManifests,
            PendingImageIndexes: pendingImageIndexes,
            StagedImageIndexes: stagedImageIndexes);
    }

    private static StagedImageManifest? TryPlanStagedImageManifest(
        KeyValuePair<string, ImageManifest> entry,
        Dictionary<PlatformKey, PlatformEntry> platformsByKey,
        RegistryTarget registryTarget,
        List<string> errors)
    {
        if (!PlatformKey.TryParse(entry.Key, out PlatformKey platformKey))
        {
            errors.Add($"'{entry.Key}' is not a valid platform key (expected '{PlatformKey.Format}').");
            return null;
        }

        if (!platformsByKey.TryGetValue(platformKey, out PlatformEntry? platformEntry))
        {
            errors.Add($"Platform '{platformKey}' is not defined in the manifest.");
            return null;
        }

        RepositoryLocation destination = registryTarget.GetRepositoryLocation(platformEntry.Repo);
        if (!TryValidateArtifactTransfer(
                key: platformEntry.Key,
                registry: entry.Value.Registry,
                repository: entry.Value.Repository,
                digest: entry.Value.Digest,
                tags: entry.Value.Tags,
                destination: destination,
                errors: errors,
                out RepositoryLocation sourceLocation,
                out string validatedDigest))
        {
            return null;
        }

        return new StagedImageManifest(
            Key: platformEntry.Key,
            Source: sourceLocation,
            Destination: destination,
            Digest: validatedDigest,
            Tags: entry.Value.Tags);
    }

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
        Dictionary<ImageKey, ImageEntry> imagesByKey,
        HashSet<ImageKey> pendingImageIndexKeys,
        RegistryTarget registryTarget,
        List<string> errors)
    {
        if (!ImageKey.TryParse(entry.Key, out ImageKey imageKey))
        {
            errors.Add($"'{entry.Key}' is not a valid image key (expected '{ImageKey.Format}').");
            return null;
        }

        if (!imagesByKey.TryGetValue(imageKey, out ImageEntry? imageEntry))
        {
            errors.Add($"Image '{imageKey}' is not defined in the manifest.");
            return null;
        }

        if (pendingImageIndexKeys.Contains(imageEntry.Key))
        {
            errors.Add($"Image '{imageEntry.Key}' has both built platforms and a pre-existing image index in the input artifacts.");
            return null;
        }

        RepositoryLocation destination = registryTarget.GetRepositoryLocation(imageEntry.Repo);
        if (!TryValidateArtifactTransfer(
                key: imageEntry.Key,
                registry: entry.Value.Registry,
                repository: entry.Value.Repository,
                digest: entry.Value.Digest,
                tags: entry.Value.Tags,
                destination: destination,
                errors: errors,
                out RepositoryLocation sourceLocation,
                out string validatedDigest))
        {
            return null;
        }

        return new StagedImageIndex(
            Key: imageEntry.Key,
            Source: sourceLocation,
            Destination: destination,
            Digest: validatedDigest,
            Tags: entry.Value.Tags,
            ManifestDigests: entry.Value.Manifests);
    }

    private static bool TryValidateArtifactTransfer(
        ArtifactKey key,
        string? registry,
        string repository,
        string? digest,
        string[] tags,
        RepositoryLocation destination,
        List<string> errors,
        out RepositoryLocation sourceLocation,
        out string validatedDigest)
    {
        string description = key switch
        {
            PlatformKey platformKey => $"Platform '{platformKey}'",
            ImageKey imageKey => $"Image index '{imageKey}'",
        };

        if (string.IsNullOrWhiteSpace(registry))
        {
            errors.Add($"{description} has no source registry (was it pushed?).");
            sourceLocation = default;
            validatedDigest = string.Empty;
            return false;
        }

        if (string.IsNullOrWhiteSpace(digest))
        {
            errors.Add($"{description} has no digest (was it pushed?).");
            sourceLocation = default;
            validatedDigest = string.Empty;
            return false;
        }

        sourceLocation = new RepositoryLocation(registry: registry, repository: repository);
        validatedDigest = digest;

        if (sourceLocation != destination && tags.Length == 0)
        {
            errors.Add($"{description} has no tags to copy to '{destination}'.");
            return false;
        }

        return true;
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;
using Microsoft.DotNet.ImageBuilder.Oras;
using OciDescriptor = OrasProject.Oras.Oci.Descriptor;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal sealed class ImagePublisher(
    DockerCli dockerCli,
    IOrasService orasService,
    ICopyImageService copyImageService,
    ILogger<ImagePublisher> logger)
{
    private const int MaxConcurrency = 8;

    private interface IStagedArtifact
    {
        ArtifactKey Key { get; }

        RepositoryLocation Source { get; }

        RepositoryLocation Destination { get; }

        string Digest { get; }

        string[] Tags { get; }

        bool IsAlreadyAtDestination => Source == Destination;
    }

    private sealed record StagedImageManifest(
        PlatformKey Key,
        RepositoryLocation Source,
        RepositoryLocation Destination,
        string Digest,
        string[] Tags) : IStagedArtifact
    {
        ArtifactKey IStagedArtifact.Key => Key;

        public ImageManifest ToImageManifest() => new()
        {
            Registry = Destination.Registry,
            Repository = Destination.Repository,
            Digest = Digest,
            Tags = [.. Tags],
        };
    }

    private sealed record PendingImageIndex(
        ImageKey Key,
        RepositoryLocation Staging,
        RepositoryLocation Destination,
        string[] ManifestDigests,
        string[] Tags);

    private sealed record StagedImageIndex(
        ImageKey Key,
        RepositoryLocation Source,
        RepositoryLocation Destination,
        string Digest,
        string[] Tags,
        string[] ManifestDigests) : IStagedArtifact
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
            Tags = [.. Tags],
            Manifests = [.. ManifestDigests],
        };
    }

    private sealed record ValidatedArtifacts(
        IReadOnlyList<StagedImageManifest> StagedImageManifests,
        IReadOnlyList<PendingImageIndex> PendingImageIndexes,
        IReadOnlyList<StagedImageIndex> PreExistingImageIndexes);

    public async Task<ImageArtifactDetails> PublishAsync(
        Manifest manifest,
        ImageArtifactDetails stagedArtifacts,
        RegistryTarget destination,
        CancellationToken cancellationToken)
    {
        ValidatedArtifacts validated = ValidateArtifacts(manifest, stagedArtifacts, destination);

        // Create OCI image indexes in the staging registry first so future pre-publish steps
        // (such as signing or attaching metadata referrers) can operate on both image manifests
        // and image indexes before they are copied to the publish registry.
        IReadOnlyList<StagedImageIndex> createdImageIndexes =
            await CreateImageIndexesInStagingAsync(validated.PendingImageIndexes, cancellationToken);

        await CopyArtifactsAsync(validated.StagedImageManifests, cancellationToken);

        List<StagedImageIndex> allStagedImageIndexes = [.. createdImageIndexes, .. validated.PreExistingImageIndexes];
        await CopyArtifactsAsync(allStagedImageIndexes, cancellationToken);

        return new ImageArtifactDetails
        {
            Manifests = validated.StagedImageManifests.ToDictionary(
                manifest => manifest.Key.ToString(),
                manifest => manifest.ToImageManifest()),
            Indexes = allStagedImageIndexes.ToDictionary(
                index => index.Key.ToString(),
                index => index.ToImageIndex()),
        };
    }

    private async Task<IReadOnlyList<StagedImageIndex>> CreateImageIndexesInStagingAsync(
        IReadOnlyList<PendingImageIndex> pendingImageIndexes,
        CancellationToken cancellationToken)
    {
        List<StagedImageIndex> stagedImageIndexes = [];

        // Groups by normalized staging registry (typically one) sequentially so each Docker login session is scoped cleanly.
        IEnumerable<IGrouping<string, PendingImageIndex>> pendingIndexesByRegistry =
            pendingImageIndexes.GroupBy(pendingImageIndex => pendingImageIndex.Staging.Registry);

        foreach (IGrouping<string, PendingImageIndex> registryGroup in pendingIndexesByRegistry)
        {
            await using IAsyncDisposable _ = await dockerCli.LoginAsync(registryGroup.Key, cancellationToken);

            (List<StagedImageIndex> succeeded, List<(PendingImageIndex Item, Exception Exception)> failures) =
                await TaskHelper.RunConcurrentlyAsync(
                    registryGroup,
                    MaxConcurrency,
                    async (pendingImageIndex, ct) =>
                    {
                        logger.LogInformation(
                            "Creating image index {Repository} [{Tags}] from {PlatformCount} platform(s)",
                            pendingImageIndex.Staging,
                            string.Join(", ", pendingImageIndex.Tags),
                            pendingImageIndex.ManifestDigests.Length);

                        string[] tagReferences = pendingImageIndex.Tags.Select(pendingImageIndex.Staging.WithTag).ToArray();
                        string[] manifestReferences = pendingImageIndex.ManifestDigests.Select(pendingImageIndex.Staging.WithDigest).ToArray();

                        await dockerCli.CreateImageIndexAsync(
                            tagReferences: tagReferences,
                            manifestReferences: manifestReferences,
                            cancellationToken: ct);

                        OciDescriptor descriptor = await orasService.GetDescriptorAsync(tagReferences[0], ct);
                        return StagedImageIndex.FromPending(pendingImageIndex, descriptor.Digest);
                    },
                    cancellationToken);

            ThrowIfFailed(
                operationDescription: "create image index",
                failures: failures,
                describeItem: pending => $"'{pending.Key}' -> '{pending.Staging}' [{string.Join(", ", pending.Tags)}]");

            stagedImageIndexes.AddRange(succeeded);
        }

        return stagedImageIndexes;
    }

    private async Task CopyArtifactsAsync(
        IReadOnlyList<IStagedArtifact> stagedArtifacts,
        CancellationToken cancellationToken)
    {
        List<(IStagedArtifact Item, Exception Exception)> failures = await TaskHelper.RunConcurrentlyAsync(
            stagedArtifacts,
            MaxConcurrency,
            CopyArtifactAsync,
            cancellationToken);

        ThrowIfFailed(
            operationDescription: "copy image",
            failures: failures,
            describeItem: artifact => $"'{artifact.Source.WithDigest(artifact.Digest)}' -> '{artifact.Destination}' [{string.Join(", ", artifact.Tags)}]");
    }

    private async Task CopyArtifactAsync(IStagedArtifact stagedArtifact, CancellationToken cancellationToken)
    {
        RepositoryLocation destination = stagedArtifact.Destination;
        string digest = stagedArtifact.Digest;

        if (stagedArtifact.IsAlreadyAtDestination)
        {
            logger.LogInformation(
                "Skipping copy for {ArtifactKey}: source and destination are identical ({Location}@{Digest})",
                stagedArtifact.Key.ToString(),
                destination,
                digest);
            return;
        }

        string sourceDigestRef = $"{stagedArtifact.Source.Repository}@{digest}";
        string[] destinationTagNames = stagedArtifact.Tags.Select(tag => $"{destination.Repository}:{tag}").ToArray();

        logger.LogInformation(
            "Copying {SourceReference} -> {DestinationRegistry} [{DestinationTags}]",
            stagedArtifact.Source.WithDigest(digest),
            destination.Registry,
            string.Join(", ", destinationTagNames));

        await copyImageService.ImportImageAsync(
            destTagNames: destinationTagNames,
            destAcrName: destination.Registry,
            srcTagName: sourceDigestRef,
            copyReferrers: true,
            cancellationToken: cancellationToken,
            srcRegistryName: stagedArtifact.Source.Registry);
    }

    private void ThrowIfFailed<TItem>(
        string operationDescription,
        List<(TItem Item, Exception Exception)> failures,
        Func<TItem, string> describeItem)
    {
        if (failures.Count == 0)
        {
            return;
        }

        foreach ((TItem item, Exception exception) in failures)
        {
            logger.LogError(exception, "Failed to {Operation} {Item}", operationDescription, describeItem(item));
        }

        string failureLines = string.Join(
            Environment.NewLine,
            failures.Select(failure => $"- {describeItem(failure.Item)}: {failure.Exception.Message}"));

        throw new InvalidOperationException(
            $"Failed to {operationDescription} ({failures.Count} failure(s)):{Environment.NewLine}{failureLines}");
    }

    private static ValidatedArtifacts ValidateArtifacts(
        Manifest manifest,
        ImageArtifactDetails stagedArtifacts,
        RegistryTarget destination)
    {
        Dictionary<PlatformKey, PlatformEntry> platformsByKey =
            manifest.GetAllPlatformEntries().ToDictionary(entry => entry.Key);

        Dictionary<ImageKey, ImageEntry> imagesByKey =
            manifest.GetAllImageEntries().ToDictionary(entry => entry.Key);

        List<string> errors = [];

        Dictionary<PlatformKey, StagedImageManifest> stagedImageManifestsByKey = [];
        foreach (KeyValuePair<string, ImageManifest> entry in stagedArtifacts.Manifests)
        {
            if (TryValidateStagedImageManifest(
                    entry,
                    platformsByKey,
                    destination,
                    errors,
                    out StagedImageManifest? stagedImageManifest))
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

                if (TryValidatePendingImageIndex(
                        imageEntry,
                        stagedImageManifestsByKey,
                        destination,
                        errors,
                        out PendingImageIndex? pendingImageIndex))
                {
                    pendingImageIndexes.Add(pendingImageIndex);
                }
            }
        }

        List<StagedImageIndex> preExistingImageIndexes = [];
        foreach (KeyValuePair<string, ImageIndex> entry in stagedArtifacts.Indexes)
        {
            if (TryValidatePreExistingImageIndex(
                    entry,
                    imagesByKey,
                    pendingImageIndexKeys,
                    destination,
                    errors,
                    out StagedImageIndex? stagedImageIndex))
            {
                preExistingImageIndexes.Add(stagedImageIndex);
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

        return new ValidatedArtifacts(
            StagedImageManifests: orderedStagedImageManifests,
            PendingImageIndexes: pendingImageIndexes,
            PreExistingImageIndexes: preExistingImageIndexes);
    }

    private static bool TryValidateStagedImageManifest(
        KeyValuePair<string, ImageManifest> entry,
        Dictionary<PlatformKey, PlatformEntry> platformsByKey,
        RegistryTarget destinationTarget,
        List<string> errors,
        [NotNullWhen(true)] out StagedImageManifest? stagedImageManifest)
    {
        stagedImageManifest = null;

        if (!PlatformKey.TryParse(entry.Key, out PlatformKey platformKey))
        {
            errors.Add($"'{entry.Key}' is not a valid platform key (expected '{PlatformKey.Format}').");
            return false;
        }

        if (!platformsByKey.TryGetValue(platformKey, out PlatformEntry? platformEntry))
        {
            errors.Add($"Platform '{platformKey}' is not defined in the manifest.");
            return false;
        }

        RepositoryLocation destination = destinationTarget.GetRepositoryLocation(platformEntry.Repo);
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
            return false;
        }

        stagedImageManifest = new StagedImageManifest(
            Key: platformEntry.Key,
            Source: sourceLocation,
            Destination: destination,
            Digest: validatedDigest,
            Tags: entry.Value.Tags);
        return true;
    }

    private static bool TryValidatePendingImageIndex(
        ImageEntry imageEntry,
        Dictionary<PlatformKey, StagedImageManifest> stagedImageManifestsByKey,
        RegistryTarget destinationTarget,
        List<string> errors,
        [NotNullWhen(true)] out PendingImageIndex? pendingImageIndex)
    {
        pendingImageIndex = null;

        PlatformKey[] declaredKeys = imageEntry.GetPlatformEntries().Select(entry => entry.Key).ToArray();
        PlatformKey[] missingPlatformKeys = declaredKeys.Where(key => !stagedImageManifestsByKey.ContainsKey(key)).ToArray();

        if (missingPlatformKeys.Length > 0)
        {
            errors.Add($"Image '{imageEntry.Key}' is missing expected platform(s) required for its shared tags: {string.Join(", ", missingPlatformKeys)}.");
            return false;
        }

        StagedImageManifest[] stagedImageManifests = declaredKeys.Select(key => stagedImageManifestsByKey[key]).ToArray();
        RepositoryLocation[] distinctSources = stagedImageManifests
            .Select(stagedImageManifest => stagedImageManifest.Source)
            .Distinct()
            .ToArray();

        if (distinctSources.Length != 1)
        {
            errors.Add($"Image '{imageEntry.Key}' has platforms across multiple source repositories ({string.Join(", ", distinctSources)}); all platforms of an image index must share one source repository.");
            return false;
        }

        pendingImageIndex = new PendingImageIndex(
            Key: imageEntry.Key,
            Staging: distinctSources[0],
            Destination: destinationTarget.GetRepositoryLocation(imageEntry.Repo),
            ManifestDigests: stagedImageManifests.Select(stagedImageManifest => stagedImageManifest.Digest).ToArray(),
            Tags: imageEntry.Image.SharedTags);
        return true;
    }

    private static bool TryValidatePreExistingImageIndex(
        KeyValuePair<string, ImageIndex> entry,
        Dictionary<ImageKey, ImageEntry> imagesByKey,
        HashSet<ImageKey> pendingImageIndexKeys,
        RegistryTarget destinationTarget,
        List<string> errors,
        [NotNullWhen(true)] out StagedImageIndex? stagedImageIndex)
    {
        stagedImageIndex = null;

        if (!ImageKey.TryParse(entry.Key, out ImageKey imageKey))
        {
            errors.Add($"'{entry.Key}' is not a valid image key (expected '{ImageKey.Format}').");
            return false;
        }

        if (!imagesByKey.TryGetValue(imageKey, out ImageEntry? imageEntry))
        {
            errors.Add($"Image '{imageKey}' is not defined in the manifest.");
            return false;
        }

        if (pendingImageIndexKeys.Contains(imageEntry.Key))
        {
            errors.Add($"Image '{imageEntry.Key}' has both built platforms and a pre-existing image index in the input artifacts.");
            return false;
        }

        RepositoryLocation destination = destinationTarget.GetRepositoryLocation(imageEntry.Repo);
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
            return false;
        }

        stagedImageIndex = new StagedImageIndex(
            Key: imageEntry.Key,
            Source: sourceLocation,
            Destination: destination,
            Digest: validatedDigest,
            Tags: entry.Value.Tags,
            ManifestDigests: entry.Value.Manifests);
        return true;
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

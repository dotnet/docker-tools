// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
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

    public async Task<ImageArtifactDetails> PublishAsync(
        Manifest manifest,
        ImageArtifactDetails stagedArtifacts,
        RegistryTarget destination,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<StagedImageManifest> stagedImageManifests =
            GetImageManifestsToCopy(manifest, stagedArtifacts, destination);

        IReadOnlyList<PendingImageIndex> pendingImageIndexes =
            GetImageIndexesToCreate(manifest, stagedImageManifests, destination);

        // Create OCI image indexes in the staging registry first so future pre-publish steps
        // (such as signing or attaching metadata referrers) can operate on both image manifests
        // and image indexes before they are copied to the publish registry.
        IReadOnlyList<StagedImageIndex> stagedImageIndexes =
            await CreateImageIndexesInStagingAsync(pendingImageIndexes, cancellationToken);

        await CopyArtifactsAsync(stagedImageManifests, cancellationToken);
        await CopyArtifactsAsync(stagedImageIndexes, cancellationToken);

        return new ImageArtifactDetails
        {
            Manifests = stagedImageManifests.ToDictionary(
                manifest => manifest.Key.ToString(),
                manifest => manifest.ToImageManifest()),
            Indexes = stagedImageIndexes.ToDictionary(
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

                        string[] tagReferences = pendingImageIndex.Tags
                            .Select(pendingImageIndex.Staging.WithTag)
                            .ToArray();

                        string[] manifestReferences = pendingImageIndex.ManifestDigests
                            .Select(pendingImageIndex.Staging.WithDigest)
                            .ToArray();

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
        List<(IStagedArtifact Item, Exception Exception)> failures =
            await TaskHelper.RunConcurrentlyAsync(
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

    // Pairs each staged image manifest with its manifest platform and where it will be copied to.
    private static StagedImageManifest[] GetImageManifestsToCopy(
        Manifest manifest,
        ImageArtifactDetails stagedArtifacts,
        RegistryTarget destination)
    {
        List<string> errors = [];

        if (stagedArtifacts.Indexes.Count > 0)
        {
            errors.Add($"Image indexes are not accepted as publish input ({string.Join(", ", stagedArtifacts.Indexes.Keys)});"
                + " publish creates image indexes from the manifest's shared tags.");
        }

        PlatformEntry[] platformEntries = manifest.GetAllPlatformEntries().ToArray();
        HashSet<string> platformKeys = platformEntries.Select(entry => entry.Key.ToString()).ToHashSet();
        IEnumerable<string> undefinedPlatformKeys = stagedArtifacts.Manifests.Keys.Where(key => !platformKeys.Contains(key));
        foreach (string key in undefinedPlatformKeys)
        {
            errors.Add($"Platform '{key}' is not defined in the manifest.");
        }

        List<StagedImageManifest> stagedImageManifests = [];
        foreach (PlatformEntry platformEntry in platformEntries)
        {
            if (!stagedArtifacts.Manifests.TryGetValue(platformEntry.Key.ToString(), out ImageManifest? imageManifest))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(imageManifest.Registry) || string.IsNullOrWhiteSpace(imageManifest.Digest))
            {
                errors.Add($"Platform '{platformEntry.Key}' has no source registry or digest (was it pushed?).");
                continue;
            }

            RepositoryLocation source = new(registry: imageManifest.Registry, repository: imageManifest.Repository);
            RepositoryLocation target = destination.GetRepositoryLocation(platformEntry.Repo);
            if (source != target && imageManifest.Tags.Length == 0)
            {
                errors.Add($"Platform '{platformEntry.Key}' has no tags to copy to '{target}'.");
                continue;
            }

            StagedImageManifest imageManifestToCopy = new(
                Key: platformEntry.Key,
                Source: source,
                Destination: target,
                Digest: imageManifest.Digest,
                Tags: imageManifest.Tags);

            stagedImageManifests.Add(imageManifestToCopy);
        }

        ThrowIfInvalidInputs(errors);
        return [.. stagedImageManifests];
    }

    // An image gets an image index when it has shared tags and at least one of its platforms was built.
    private static PendingImageIndex[] GetImageIndexesToCreate(
        Manifest manifest,
        IReadOnlyList<StagedImageManifest> stagedImageManifests,
        RegistryTarget destination)
    {
        Dictionary<PlatformKey, StagedImageManifest> stagedImageManifestsByKey =
            stagedImageManifests.ToDictionary(stagedImageManifest => stagedImageManifest.Key);

        List<string> errors = [];
        List<PendingImageIndex> pendingImageIndexes = [];

        IEnumerable<ImageEntry> imagesWithSharedTags =
            manifest.GetAllImageEntries().Where(entry => entry.Image.SharedTags.Length > 0);

        foreach (ImageEntry imageEntry in imagesWithSharedTags)
        {
            PlatformKey[] platformKeys = imageEntry.GetPlatformEntries()
                .Select(entry => entry.Key)
                .ToArray();

            StagedImageManifest[] builtPlatforms = platformKeys
                .Where(stagedImageManifestsByKey.ContainsKey)
                .Select(key => stagedImageManifestsByKey[key])
                .ToArray();

            if (builtPlatforms.Length == 0)
            {
                continue;
            }

            if (builtPlatforms.Length < platformKeys.Length)
            {
                IEnumerable<PlatformKey> missingPlatformKeys =
                    platformKeys.Where(key => !stagedImageManifestsByKey.ContainsKey(key));

                errors.Add(
                    $"Image '{imageEntry.Key}' is missing expected platform(s) required for its shared tags: "
                    + string.Join(", ", missingPlatformKeys));

                continue;
            }

            RepositoryLocation[] sources = builtPlatforms
                .Select(stagedImageManifest => stagedImageManifest.Source)
                .Distinct()
                .ToArray();

            if (sources.Length != 1)
            {
                errors.Add(
                    $"Image '{imageEntry.Key}' has platforms across multiple source repositories ({string.Join(", ", sources)});"
                    + " all platforms of an image index must share one source repository.");
                continue;
            }

            PendingImageIndex imageIndexToCreate = new(
                Key: imageEntry.Key,
                Staging: sources[0],
                Destination: destination.GetRepositoryLocation(imageEntry.Repo),
                ManifestDigests: builtPlatforms.Select(stagedImageManifest => stagedImageManifest.Digest).ToArray(),
                Tags: imageEntry.Image.SharedTags);

            pendingImageIndexes.Add(imageIndexToCreate);
        }

        ThrowIfInvalidInputs(errors);
        return [.. pendingImageIndexes];
    }

    private static void ThrowIfInvalidInputs(List<string> errors)
    {
        if (errors.Count > 0)
        {
            throw new ImageBuilderConfigurationException($"""
                Invalid publish inputs ({errors.Count} issue(s)):
                {string.Join(Environment.NewLine, errors.Select(error => $"- {error}"))}
                """);
        }
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal sealed class ImageCopier(ICopyImageService copyImageService, ILogger<ImageCopier> logger)
{
    public async Task<ImageManifest> CopyImageManifestAsync(
        StagedImageManifest stagedImageManifest,
        CancellationToken cancellationToken)
    {
        CopiedArtifact copied = await CopyAsync(stagedImageManifest, cancellationToken);
        return new ImageManifest
        {
            Registry = copied.Location.Registry,
            Repository = copied.Location.Repository,
            Digest = copied.Digest,
            Tags = copied.Tags.ToArray(),
        };
    }

    public async Task<ImageIndex> CopyImageIndexAsync(
        StagedImageIndex stagedImageIndex,
        CancellationToken cancellationToken)
    {
        CopiedArtifact copied = await CopyAsync(stagedImageIndex, cancellationToken);
        return new ImageIndex
        {
            Registry = copied.Location.Registry,
            Repository = copied.Location.Repository,
            Digest = copied.Digest,
            Tags = copied.Tags.ToArray(),
            Manifests = stagedImageIndex.ManifestDigests.ToArray(),
        };
    }

    private async Task<CopiedArtifact> CopyAsync(
        IStagedArtifact stagedArtifact,
        CancellationToken cancellationToken)
    {
        RepositoryLocation destination = stagedArtifact.Destination;
        string digest = stagedArtifact.Digest;
        IReadOnlyList<string> tags = stagedArtifact.Tags;

        if (stagedArtifact.IsAlreadyAtDestination)
        {
            logger.LogInformation(
                "Skipping copy for {ArtifactKey}: source and destination are identical ({Location}@{Digest})",
                stagedArtifact.Key.ToString(),
                destination,
                digest);

            return new CopiedArtifact(destination, digest, tags);
        }

        string sourceDigestRef = $"{stagedArtifact.Source.Repository}@{digest}";
        string[] destinationTagNames = tags.Select(tag => $"{destination.Repository}:{tag}").ToArray();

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

        return new CopiedArtifact(destination, digest, tags);
    }

    private sealed record CopiedArtifact(RepositoryLocation Location, string Digest, IReadOnlyList<string> Tags);
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Oras;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

// A base image observed at build time: its Docker-normalized reference and the top-level
// manifest/index digest resolved for that reference.
internal readonly record struct BaseImage(string Reference, string Digest);

// Schema persisted in the public "application/vnd.microsoft.imagebuilder.image-info.v1" OCI referrer.
internal sealed record ImageInfo(IReadOnlyList<BaseImage> BaseImages);

internal sealed class ImageInfoMetadataService(IOrasService orasService)
{
    public Task<string> AttachAsync(
        string digestReference,
        ImageInfo imageInfo,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(digestReference);
        ArgumentNullException.ThrowIfNull(imageInfo);

        Dictionary<string, string> annotations = new()
        {
            [ImageBuilderAnnotations.BaseImages] = SerializeBaseImages(imageInfo.BaseImages)
        };

        return orasService.AttachArtifactAsync(
            reference: digestReference,
            artifactType: OciArtifactType.ImageInfo,
            annotations: annotations,
            cancellationToken: cancellationToken);
    }

    public async Task<ImageInfo?> GetLatestAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        IReadOnlyList<ReferrerInfo> referrers =
            await orasService.GetReferrersAsync(reference, cancellationToken, isDryRun: false);

        ReferrerInfo? latestReferrer = referrers
            .Where(referrer => referrer.ArtifactType == OciArtifactType.ImageInfo && !referrer.IsInternal)
            .OrderByDescending(referrer => referrer.Created)
            .FirstOrDefault();

        if (latestReferrer is null)
        {
            return null;
        }

        if (latestReferrer.Annotations?.TryGetValue(ImageBuilderAnnotations.BaseImages, out string? json) != true
            || string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException(
                $"Referrer '{latestReferrer.Digest}' on '{reference}' is missing annotation '{ImageBuilderAnnotations.BaseImages}'.");
        }

        Dictionary<string, string?>? rawBaseImages;
        try
        {
            rawBaseImages = JsonSerializer.Deserialize<Dictionary<string, string?>>(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"Referrer '{latestReferrer.Digest}' on '{reference}' has invalid JSON in '{ImageBuilderAnnotations.BaseImages}'.",
                ex);
        }

        if (rawBaseImages is null)
        {
            throw new InvalidDataException(
                $"Referrer '{latestReferrer.Digest}' on '{reference}' has null '{ImageBuilderAnnotations.BaseImages}' metadata.");
        }

        List<BaseImage> baseImages = [];
        foreach ((string baseReference, string? digest) in rawBaseImages)
        {
            if (string.IsNullOrWhiteSpace(baseReference) || string.IsNullOrWhiteSpace(digest))
            {
                throw new InvalidDataException(
                    $"Referrer '{latestReferrer.Digest}' on '{reference}' has an empty base image reference or digest in '{ImageBuilderAnnotations.BaseImages}'.");
            }

            baseImages.Add(new BaseImage(Reference: baseReference, Digest: digest));
        }

        return new ImageInfo(baseImages);
    }

    private static string SerializeBaseImages(IReadOnlyList<BaseImage> baseImages)
    {
        ArgumentNullException.ThrowIfNull(baseImages);

        SortedDictionary<string, string> sortedBaseImages = [with(StringComparer.Ordinal)];
        foreach (BaseImage baseImage in baseImages)
        {
            sortedBaseImages[baseImage.Reference] = baseImage.Digest;
        }

        return JsonSerializer.Serialize(sortedBaseImages);
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Oras;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

// A base image observed at build time: its Docker-normalized reference and the top-level
// manifest/index digest resolved for that reference.
public readonly record struct BaseImage(string Reference, string Digest);

// Schema persisted in the public "application/vnd.microsoft.imagebuilder.image-info.v1" OCI referrer.
public sealed record ImageInfo(IReadOnlyList<BaseImage> BaseImages)
{
    /// <summary>
    /// Returns whether this image info records the same base image references, each with the same digest, as <paramref name="other"/>, regardless of order.
    /// </summary>
    public bool IsEquivalentTo(ImageInfo other) => BaseImages.ToHashSet().SetEquals(other.BaseImages);

    /// <summary>
    /// Serializes the base images to the JSON stored in the image info referrer's annotation.
    /// </summary>
    public string Serialize()
    {
        SortedDictionary<string, string> digestsByBaseImageReference = [with(StringComparer.Ordinal)];
        foreach (BaseImage baseImage in BaseImages)
        {
            digestsByBaseImageReference[baseImage.Reference] = baseImage.Digest;
        }

        return JsonSerializer.Serialize(digestsByBaseImageReference);
    }

    /// <summary>
    /// Deserializes image info from the JSON stored in an image info referrer's annotation.
    /// </summary>
    public static Result<ImageInfo, ImageInfoDeserializationError> Deserialize(string json)
    {
        Dictionary<string, string?>? digestsByBaseImageReference;
        try
        {
            digestsByBaseImageReference = JsonSerializer.Deserialize<Dictionary<string, string?>>(json);
        }
        catch (JsonException ex)
        {
            return new ImageInfoDeserializationError($"Image info is not valid JSON: {ex.Message}");
        }

        if (digestsByBaseImageReference is null)
        {
            return new ImageInfoDeserializationError("Image info is null.");
        }

        List<BaseImage> baseImages = [];
        foreach ((string baseImageReference, string? baseImageDigest) in digestsByBaseImageReference)
        {
            if (string.IsNullOrWhiteSpace(baseImageReference) || string.IsNullOrWhiteSpace(baseImageDigest))
            {
                return new ImageInfoDeserializationError("Image info has an empty base image reference or digest.");
            }

            baseImages.Add(new BaseImage(Reference: baseImageReference, Digest: baseImageDigest));
        }

        return new ImageInfo(baseImages);
    }
}

public sealed record ImageInfoDeserializationError(string Message);

/// <summary>
/// The image to look up image info for doesn't exist.
/// </summary>
public sealed record PublishedImageNotFound;

/// <summary>
/// The image exists, but has no image info.
/// </summary>
public sealed record ImageInfoNotFound;

/// <summary>
/// The image's latest image info can't be read.
/// </summary>
public sealed record InvalidImageInfo(string Reason);

/// <summary>
/// The outcome of looking up an image's latest image info.
/// </summary>
public readonly union ImageInfoLookupResult(ImageInfo, PublishedImageNotFound, ImageInfoNotFound, InvalidImageInfo);

/// <summary>
/// New image info was attached to the image as the referrer with <paramref name="ArtifactDigest"/>.
/// </summary>
public sealed record ImageInfoAttached(string ArtifactDigest);

/// <summary>
/// The image's latest image info is equivalent to the new image info, so nothing was attached.
/// </summary>
public sealed record ImageInfoUpToDate;

/// <summary>
/// The outcome of attaching image info to an image.
/// </summary>
public readonly union ImageInfoAttachResult(ImageInfoAttached, ImageInfoUpToDate, PublishedImageNotFound, InvalidImageInfo);

public sealed class ImageInfoMetadataService(IOrasService orasService)
{
    public async Task<ImageInfoAttachResult> AttachAsync(
        string digestReference,
        ImageInfo imageInfo,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(digestReference);
        ArgumentNullException.ThrowIfNull(imageInfo);

        ImageInfoLookupResult latestLookupResult = await GetLatestAsync(digestReference, cancellationToken);

        return latestLookupResult switch
        {
            ImageInfo latestImageInfo when latestImageInfo.IsEquivalentTo(imageInfo) => new ImageInfoUpToDate(),
            // Accept ImageInfo here because the same image can theoretically be rebuilt from a newer base image or
            // intermediate image but still result in identical image contents. In this case, we have to attach a new
            // referrer to the image to record the fact that we did build with the new base/intermediate image. This
            // keeps the image from appearing out of date and triggering further unnecessary rebuilds.
            ImageInfo or ImageInfoNotFound =>
                await AttachImageInfoArtifactAsync(digestReference, imageInfo, cancellationToken),
            PublishedImageNotFound publishedImageNotFound => publishedImageNotFound,
            InvalidImageInfo invalidImageInfo => invalidImageInfo,
        };
    }

    private async Task<ImageInfoAttached> AttachImageInfoArtifactAsync(
        string digestReference,
        ImageInfo imageInfo,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> annotations = new()
        {
            [ImageBuilderAnnotations.BaseImages] = imageInfo.Serialize()
        };

        string artifactDigest = await orasService.AttachArtifactAsync(
            reference: digestReference,
            artifactType: OciArtifactType.ImageInfo,
            annotations: annotations,
            cancellationToken: cancellationToken);

        return new ImageInfoAttached(artifactDigest);
    }

    public async Task<ImageInfoLookupResult> GetLatestAsync(string reference, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        IReadOnlyList<ReferrerInfo> referrers;
        try
        {
            referrers = await orasService.GetReferrersAsync(reference, cancellationToken, isDryRun: false);
        }
        catch (Exception ex) when (ex.IsNotFound)
        {
            return new PublishedImageNotFound();
        }

        ReferrerInfo? latestReferrer = referrers
            .Where(referrer => referrer.ArtifactType == OciArtifactType.ImageInfo && !referrer.IsInternal)
            .OrderByDescending(referrer => referrer.Created)
            .FirstOrDefault();

        if (latestReferrer is null)
        {
            return new ImageInfoNotFound();
        }

        string? baseImagesJson = latestReferrer.Annotations?.GetValueOrDefault(ImageBuilderAnnotations.BaseImages);
        if (string.IsNullOrWhiteSpace(baseImagesJson))
        {
            return new InvalidImageInfo(
                $"Referrer '{latestReferrer.Digest}' on '{reference}' is missing annotation '{ImageBuilderAnnotations.BaseImages}'.");
        }

        return ImageInfo.Deserialize(baseImagesJson) switch
        {
            ImageInfo imageInfo => imageInfo,
            ImageInfoDeserializationError error => new InvalidImageInfo(
                $"Referrer '{latestReferrer.Digest}' on '{reference}' has invalid '{ImageBuilderAnnotations.BaseImages}' metadata: {error.Message}"),
        };
    }
}

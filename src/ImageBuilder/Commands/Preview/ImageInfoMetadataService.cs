// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Oras;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal sealed class ImageInfoMetadataService(IOrasService orasService)
{
    public const string ArtifactType = "application/vnd.microsoft.imagebuilder.image-info.v1";
    public const string BaseImagesAnnotation = "vnd.microsoft.imagebuilder.base-images";

    public Task<string> AttachBaseImagesAsync(
        string digestReference,
        IReadOnlyDictionary<string, string> baseImages,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(digestReference);
        ArgumentNullException.ThrowIfNull(baseImages);

        Dictionary<string, string> annotations = new()
        {
            [BaseImagesAnnotation] = SerializeBaseImages(baseImages)
        };

        return orasService.AttachArtifactAsync(
            reference: digestReference,
            artifactType: ArtifactType,
            annotations: annotations,
            cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, string>?> GetLatestBaseImagesAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        IReadOnlyList<ReferrerInfo> referrers =
            await orasService.GetReferrersAsync(reference, cancellationToken, isDryRun: false);

        ReferrerInfo? latestReferrer = referrers
            .Where(referrer => referrer.ArtifactType == ArtifactType && !referrer.IsInternal)
            .OrderByDescending(referrer => referrer.Created)
            .FirstOrDefault();

        if (latestReferrer?.Annotations?.TryGetValue(BaseImagesAnnotation, out string? json) != true
            || string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string SerializeBaseImages(IReadOnlyDictionary<string, string> baseImages)
    {
        ArgumentNullException.ThrowIfNull(baseImages);

        SortedDictionary<string, string> sortedBaseImages = new(
            baseImages.ToDictionary(pair => pair.Key, pair => pair.Value),
            StringComparer.Ordinal);

        return JsonSerializer.Serialize(sortedBaseImages);
    }
}

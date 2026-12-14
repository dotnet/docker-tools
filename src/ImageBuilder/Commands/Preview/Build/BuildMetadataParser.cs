// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed record ParsedBuildMetadata(
    string ContainerImageDigest,
    IReadOnlyList<BaseImage> BaseImages);

internal static class BuildMetadataParser
{
    private const string DockerPurlPrefix = "pkg:docker/";
    private const string OciPurlPrefix = "pkg:oci/";

    private sealed record BuildMetadataDocument(
        [property: JsonPropertyName("buildx.build.provenance")] BuildProvenance? Provenance,
        [property: JsonPropertyName("containerimage.digest")] string? ContainerImageDigest);

    private sealed record BuildProvenance(
        [property: JsonPropertyName("buildType")] string? BuildType,
        [property: JsonPropertyName("materials")] BuildMaterial[]? Materials,
        [property: JsonPropertyName("invocation")] BuildInvocation? Invocation);

    private sealed record BuildInvocation(
        [property: JsonPropertyName("parameters")] BuildParameters? Parameters);

    private sealed record BuildParameters(
        [property: JsonPropertyName("frontend")] string? Frontend,
        [property: JsonPropertyName("args")] Dictionary<string, string>? Args);

    private sealed record BuildMaterial(
        [property: JsonPropertyName("uri")] string? Uri,
        [property: JsonPropertyName("digest")] Dictionary<string, string>? Digest);

    public static ParsedBuildMetadata Parse(string metadataJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataJson);

        BuildMetadataDocument? metadata;
        try
        {
            metadata = JsonSerializer.Deserialize<BuildMetadataDocument>(metadataJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Failed to parse BuildKit metadata JSON.", ex);
        }

        BuildProvenance? provenance = metadata?.Provenance;
        if (provenance is null || string.IsNullOrWhiteSpace(provenance.BuildType))
        {
            throw new InvalidDataException(
                "BuildKit metadata is missing valid provenance data."
                + " This typically indicates a version mismatch between docker-buildx and the Docker daemon"
                + " (for example, buildx < 0.26 talking to Docker Engine >= 29.3).");
        }

        if (string.IsNullOrWhiteSpace(metadata?.ContainerImageDigest))
        {
            throw new InvalidDataException("BuildKit metadata is missing 'containerimage.digest'.");
        }

        string? frontendReference = GetSyntaxFrontendReference(provenance.Invocation?.Parameters);

        Dictionary<string, string> baseImagesByReference = [with(StringComparer.Ordinal)];
        foreach (BuildMaterial material in provenance.Materials ?? [])
        {
            if (string.IsNullOrWhiteSpace(material.Uri)
                || material.Digest?.TryGetValue("sha256", out string? sha256) != true
                || string.IsNullOrWhiteSpace(sha256))
            {
                continue;
            }

            string? imageReference = ConvertDockerPurlToReference(material.Uri);
            if (imageReference is null)
            {
                continue;
            }

            if (frontendReference is not null
                && imageReference.Equals(frontendReference, StringComparison.Ordinal))
            {
                continue;
            }

            string digest = sha256.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? sha256.ToLowerInvariant()
                : $"sha256:{sha256.ToLowerInvariant()}";

            baseImagesByReference[imageReference] = digest;
        }

        BaseImage[] baseImages = baseImagesByReference
            .Select(pair => new BaseImage(Reference: pair.Key, Digest: pair.Value))
            .ToArray();

        return new ParsedBuildMetadata(
            ContainerImageDigest: metadata.ContainerImageDigest,
            BaseImages: baseImages);
    }

    private static string? GetSyntaxFrontendReference(BuildParameters? parameters)
    {
        if (parameters?.Frontend is null
            || !parameters.Frontend.Equals("gateway.v0", StringComparison.OrdinalIgnoreCase)
            || parameters.Args?.TryGetValue("source", out string? source) != true
            || string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        return DockerImageReference.Normalize(source);
    }

    private static string? ConvertDockerPurlToReference(string purl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purl);

        string? remainder = purl.StartsWith(DockerPurlPrefix, StringComparison.OrdinalIgnoreCase)
            ? purl[DockerPurlPrefix.Length..]
            : purl.StartsWith(OciPurlPrefix, StringComparison.OrdinalIgnoreCase)
                ? purl[OciPurlPrefix.Length..]
                : null;

        if (remainder is null)
        {
            return null;
        }

        int fragmentIndex = remainder.IndexOf('#');
        if (fragmentIndex >= 0)
        {
            remainder = remainder[..fragmentIndex];
        }

        string? digestQualifier = null;
        int queryIndex = remainder.IndexOf('?');
        if (queryIndex >= 0)
        {
            string query = remainder[(queryIndex + 1)..];
            remainder = remainder[..queryIndex];

            foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equalsIndex = pair.IndexOf('=');
                if (equalsIndex <= 0)
                {
                    continue;
                }

                string key = Uri.UnescapeDataString(pair[..equalsIndex]);
                string value = Uri.UnescapeDataString(pair[(equalsIndex + 1)..]);

                if (key.Equals("ref_type", StringComparison.OrdinalIgnoreCase)
                    && (value.Equals("blob", StringComparison.OrdinalIgnoreCase)
                        || value.Equals("bundle", StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }

                if (key.Equals("digest", StringComparison.OrdinalIgnoreCase))
                {
                    digestQualifier = value;
                }
            }
        }

        int atIndex = remainder.LastIndexOf('@');
        string rawPath = atIndex >= 0 ? remainder[..atIndex] : remainder;
        string version = atIndex >= 0 ? Uri.UnescapeDataString(remainder[(atIndex + 1)..]) : string.Empty;

        string decodedPath = string.Join(
            '/',
            rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString));

        if (string.IsNullOrWhiteSpace(decodedPath))
        {
            return null;
        }

        string rawReference = !string.IsNullOrEmpty(version)
            ? version.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? $"{decodedPath}@{version.ToLowerInvariant()}"
                : $"{decodedPath}:{version}"
            : !string.IsNullOrEmpty(digestQualifier)
                ? $"{decodedPath}@{digestQualifier.ToLowerInvariant()}"
                : $"{decodedPath}:latest";

        return DockerImageReference.Normalize(rawReference);
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed record BuildMetadataParseResult(
    bool HasValidProvenance,
    string? ContainerImageDigest,
    IReadOnlyDictionary<string, string> BaseImages);

internal static class BuildMetadataParser
{
    private const string DockerPurlPrefix = "pkg:docker/";
    private const string OciPurlPrefix = "pkg:oci/";

    private sealed record BuildMetadata(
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

    public static BuildMetadataParseResult ParseBaseImages(string metadataJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataJson);

        BuildMetadata? metadata;
        try
        {
            metadata = JsonSerializer.Deserialize<BuildMetadata>(metadataJson);
        }
        catch (JsonException)
        {
            return new BuildMetadataParseResult(
                HasValidProvenance: false,
                ContainerImageDigest: null,
                BaseImages: new Dictionary<string, string>());
        }

        BuildProvenance? provenance = metadata?.Provenance;
        if (provenance is null || string.IsNullOrWhiteSpace(provenance.BuildType))
        {
            return new BuildMetadataParseResult(
                HasValidProvenance: false,
                ContainerImageDigest: metadata?.ContainerImageDigest,
                BaseImages: new Dictionary<string, string>());
        }

        string? frontendReference = GetSyntaxFrontendReference(provenance.Invocation?.Parameters);

        Dictionary<string, string> baseImages = [];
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
                && imageReference.Equals(frontendReference, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string digest = sha256.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? sha256.ToLowerInvariant()
                : $"sha256:{sha256.ToLowerInvariant()}";

            baseImages[imageReference] = digest;
        }

        return new BuildMetadataParseResult(
            HasValidProvenance: true,
            ContainerImageDigest: metadata?.ContainerImageDigest,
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

        return NormalizeImageReference(source);
    }

    public static string? ConvertDockerPurlToReference(string purl)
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

        return NormalizeImageReference(rawReference);
    }

    public static string NormalizeImageReference(string imageReference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageReference);

        ImageName parsed = ImageName.Parse(imageReference, autoResolveImpliedNames: true);
        string tag = string.IsNullOrEmpty(parsed.Tag) && string.IsNullOrEmpty(parsed.Digest)
            ? "latest"
            : parsed.Tag;

        return new ImageName(
            registry: parsed.Registry.ToLowerInvariant(),
            repo: parsed.Repo,
            tag: tag,
            digest: parsed.Digest.ToLowerInvariant()).ToString();
    }
}

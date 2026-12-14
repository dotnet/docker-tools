// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal static class DockerImageReference
{
    private const string DockerHubIndexRegistry = "index.docker.io";
    private const string LocalhostRegistry = "localhost";
    private const string LibraryRepoPrefix = "library/";

    public static string Normalize(string imageReference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageReference);
        return ParseNormalized(imageReference).ToString();
    }

    // Matches BuildKit's NamedContext lookup key:
    // strings.TrimSuffix(reference.FamiliarString(ParseNormalizedNamed(from)), ":latest")
    public static string FormatBuildKitContextKey(string imageReference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageReference);
        ImageName normalized = ParseNormalized(imageReference);

        string repositoryPart;
        if (normalized.Registry == DockerHelper.DockerHubRegistry)
        {
            if (normalized.Repo.StartsWith(LibraryRepoPrefix, StringComparison.Ordinal))
            {
                string unprefixedRepo = normalized.Repo[LibraryRepoPrefix.Length..];
                repositoryPart = unprefixedRepo.Contains('/') ? normalized.Repo : unprefixedRepo;
            }
            else
            {
                repositoryPart = normalized.Repo;
            }
        }
        else
        {
            repositoryPart = $"{normalized.Registry}/{normalized.Repo}";
        }

        string tagSuffix = string.IsNullOrEmpty(normalized.Tag) || normalized.Tag == "latest"
            ? string.Empty
            : $":{normalized.Tag}";
        string digestSuffix = string.IsNullOrEmpty(normalized.Digest)
            ? string.Empty
            : $"@{normalized.Digest}";

        return $"{repositoryPart}{tagSuffix}{digestSuffix}";
    }

    private static ImageName ParseNormalized(string imageReference)
    {
        string remaining = imageReference;
        string? registry = null;

        int firstSlashIndex = remaining.IndexOf('/');
        if (firstSlashIndex >= 0)
        {
            string firstSegment = remaining[..firstSlashIndex];
            if (firstSegment.Contains('.')
                || firstSegment.Contains(':')
                || firstSegment.Equals(LocalhostRegistry, StringComparison.OrdinalIgnoreCase))
            {
                registry = firstSegment.ToLowerInvariant();
                remaining = remaining[(firstSlashIndex + 1)..];
            }
        }

        registry ??= DockerHelper.DockerHubRegistry;
        if (registry == DockerHubIndexRegistry)
        {
            registry = DockerHelper.DockerHubRegistry;
        }

        string? digest = null;
        int atIndex = remaining.IndexOf('@');
        if (atIndex >= 0)
        {
            digest = remaining[(atIndex + 1)..].ToLowerInvariant();
            remaining = remaining[..atIndex];
        }

        string? tag = null;
        int colonIndex = remaining.IndexOf(':');
        if (colonIndex >= 0)
        {
            tag = remaining[(colonIndex + 1)..];
            remaining = remaining[..colonIndex];
        }

        string repo = registry == DockerHelper.DockerHubRegistry && !remaining.Contains('/')
            ? $"{LibraryRepoPrefix}{remaining}"
            : remaining;

        if (string.IsNullOrEmpty(tag) && string.IsNullOrEmpty(digest))
        {
            tag = "latest";
        }

        return new ImageName(
            registry: registry,
            repo: repo,
            tag: tag,
            digest: digest);
    }
}

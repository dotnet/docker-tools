// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

namespace Microsoft.DotNet.ImageBuilder;

public record ImageName
{
    private const string DockerHubIndexRegistry = "index.docker.io";
    private const string LocalhostRegistry = "localhost";
    private const string LibraryRepoPrefix = "library/";

    public ImageName(string? registry, string repo, string? tag, string? digest)
    {
        Registry = registry ?? "";
        Repo = repo;
        Tag = tag ?? "";
        Digest = digest ?? "";
    }

    public string Registry { get; }
    public string Repo { get; }
    public string Tag { get; }
    public string Digest { get; }

    /// <summary>
    /// Implicitly converts a string to an ImageName.
    /// </summary>
    public static implicit operator ImageName(string imageName) => Parse(imageName, true);

    /// <summary>
    /// Implicitly converts an ImageName to a string.
    /// </summary>
    public static implicit operator string(ImageName imageName) => imageName.ToString();

    /// <summary>
    /// Formats the image name as a string.
    /// </summary>
    public override string ToString()
    {
        string imageName = string.IsNullOrWhiteSpace(Registry) ? Repo : $"{Registry}/{Repo}";

        if (!string.IsNullOrWhiteSpace(Tag))
        {
            imageName = $"{imageName}:{Tag}";
        }

        if (!string.IsNullOrWhiteSpace(Digest))
        {
            imageName = $"{imageName}@{Digest}";
        }

        return imageName;
    }

    /// <summary>
    /// Formats the image name the way Docker displays it, without the Docker Hub registry or "library/" prefix.
    /// </summary>
    public string ToFamiliarString()
    {
        if (Registry != DockerHelper.DockerHubRegistry)
        {
            return ToString();
        }

        // Docker hides "library/" only for single-segment repos: "library/ubuntu" but not "library/foo/bar".
        string unprefixedRepo = Repo.TrimStartString(LibraryRepoPrefix);
        string familiarRepo = unprefixedRepo.Contains('/') ? Repo : unprefixedRepo;
        return new ImageName(registry: null, repo: familiarRepo, tag: Tag, digest: Digest).ToString();
    }

    public static string Normalize(string imageReference) => ParseNormalized(imageReference).ToString();

    public static ImageName ParseNormalized(string imageReference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageReference);

        ImageName parsed = Parse(imageReference, autoResolveImpliedNames: true);

        string registry = parsed.Registry.ToLowerInvariant();
        if (registry == DockerHubIndexRegistry)
        {
            registry = DockerHelper.DockerHubRegistry;
        }

        string repo = registry == DockerHelper.DockerHubRegistry && !parsed.Repo.Contains('/')
            ? $"{LibraryRepoPrefix}{parsed.Repo}"
            : parsed.Repo;

        string? digest = string.IsNullOrEmpty(parsed.Digest)
            ? null
            : parsed.Digest.ToLowerInvariant();

        string? tag = string.IsNullOrEmpty(parsed.Tag) && digest is null
            ? "latest"
            : parsed.Tag;

        return new ImageName(
            registry: registry,
            repo: repo,
            tag: tag,
            digest: digest);
    }

    /// <summary>
    /// Parses an image name into its constituent parts.
    /// </summary>
    /// <param name="imageName">The image name to parse.</param>
    /// <param name="autoResolveImpliedNames">
    /// Whether to resolve implied parts of the image name like repo and registry (for Docker Hub images).
    /// </param>
    public static ImageName Parse(string imageName, bool autoResolveImpliedNames = false)
    {
        string? registry = null;
        int separatorIndex = imageName.IndexOf('/');
        if (separatorIndex >= 0)
        {
            string firstSegment = imageName[..separatorIndex];
            if (firstSegment.Contains('.')
                || firstSegment.Contains(':')
                || firstSegment.Equals(LocalhostRegistry, StringComparison.OrdinalIgnoreCase))
            {
                registry = firstSegment;
                imageName = imageName[(separatorIndex + 1)..];
            }
        }

        if (registry is null && autoResolveImpliedNames)
        {
            registry = DockerHelper.DockerHubRegistry;
        }

        string? digest = null;
        int atIndex = imageName.IndexOf('@');
        if (atIndex >= 0)
        {
            digest = imageName[(atIndex + 1)..];
            imageName = imageName[..atIndex];
        }

        string? tag = null;
        int colonIndex = imageName.IndexOf(':');
        if (colonIndex >= 0)
        {
            tag = imageName[(colonIndex + 1)..];
            imageName = imageName[..colonIndex];
        }

        string repo = imageName;
        if (autoResolveImpliedNames && registry == DockerHelper.DockerHubRegistry && !repo.Contains('/'))
        {
            repo = $"{LibraryRepoPrefix}{repo}";
        }

        return new ImageName(registry, repo, tag, digest);
    }
}

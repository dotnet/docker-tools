// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal sealed record RegistryTarget
{
    public RegistryTarget(string registry, string repoPrefix)
    {
        Registry = NormalizeRegistry(registry);
        RepoPrefix = repoPrefix;
    }

    public string Registry { get; }

    public string RepoPrefix { get; }

    public RepositoryLocation GetRepositoryLocation(Repo repo) =>
        new(registry: Registry, repository: $"{RepoPrefix}{repo.Name}");

    public static string? GetRegistry(Manifest manifest, string? registryOverride)
    {
        if (!string.IsNullOrWhiteSpace(registryOverride))
        {
            return NormalizeRegistry(registryOverride);
        }

        if (!string.IsNullOrWhiteSpace(manifest.Registry))
        {
            return NormalizeRegistry(manifest.Registry);
        }

        return null;
    }

    public static string NormalizeRegistry(string registry) =>
        registry.TrimEnd('/').ToLowerInvariant();
}

internal readonly record struct RepositoryLocation
{
    public RepositoryLocation(string registry, string repository)
    {
        Registry = RegistryTarget.NormalizeRegistry(registry);
        Repository = repository;
    }

    public string Registry { get; }

    public string Repository { get; }

    public string WithTag(string tag) => $"{Registry}/{Repository}:{tag}";

    public string WithDigest(string digest) => $"{Registry}/{Repository}@{digest}";

    public override string ToString() => $"{Registry}/{Repository}";
}

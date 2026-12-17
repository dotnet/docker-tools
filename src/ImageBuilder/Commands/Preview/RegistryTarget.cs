// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed record RegistryTarget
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

    public static string? GetManifestRegistry(Manifest manifest) =>
        string.IsNullOrWhiteSpace(manifest.Registry)
            ? null
            : NormalizeRegistry(manifest.Registry);

    public static string? GetRegistry(Manifest manifest, string? registryOverride) =>
        !string.IsNullOrWhiteSpace(registryOverride)
            ? NormalizeRegistry(registryOverride)
            : GetManifestRegistry(manifest);

    public static string NormalizeRegistry(string registry) =>
        registry.TrimEnd('/').ToLowerInvariant();
}

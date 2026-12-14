// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal readonly record struct ParentImageRedirect(
    string CanonicalReference,
    string TargetReference,
    string Digest);

/// <summary>
/// Maps DependsOn parent image references between their Docker-normalized canonical manifest
/// reference (using docker.io when the manifest omits a registry) and their normalized reference
/// in the target registry/repo-prefix.
/// </summary>
internal sealed class ParentImageReferenceMap(
    DependencyGraph dependencyGraph,
    RegistryTarget registryTarget)
{
    private readonly record struct ParentReferencePair(
        string CanonicalReference,
        string TargetReference);

    public IReadOnlyList<ParentImageRedirect> GetBuiltParentRedirects(
        PlatformKey platformKey,
        IReadOnlyDictionary<PlatformKey, string> pushedDigests)
    {
        List<ParentImageRedirect> redirects = [];
        foreach (PlatformKey dependencyKey in dependencyGraph.Dependencies[platformKey])
        {
            // Parents not built in this run are left unredirected so partial builds pull them from
            // their canonical reference rather than failing against an empty per-build repo prefix.
            if (!pushedDigests.TryGetValue(dependencyKey, out string? pushedDigest))
            {
                continue;
            }

            foreach (ParentReferencePair pair in GetParentReferencePairs(dependencyKey))
            {
                // Always include built parents even when target == canonical so DockerImageBuilder
                // pins by digest instead of hitting a stale local cache or tag race.
                redirects.Add(new ParentImageRedirect(
                    CanonicalReference: pair.CanonicalReference,
                    TargetReference: pair.TargetReference,
                    Digest: pushedDigest));
            }
        }

        return redirects;
    }

    // Translates a recorded canonical parent reference to the target registry/repo-prefix.
    // External base images (not DependsOn parents) pass through unchanged.
    // Assumes every DependsOn parent is published at registryTarget (which checkBaseImages also verifies).
    public string MapCanonicalToTarget(PlatformKey platformKey, string canonicalReference)
    {
        foreach (PlatformKey dependencyKey in dependencyGraph.Dependencies[platformKey])
        {
            foreach (ParentReferencePair pair in GetParentReferencePairs(dependencyKey))
            {
                if (string.Equals(pair.CanonicalReference, canonicalReference, StringComparison.Ordinal))
                {
                    return pair.TargetReference;
                }
            }
        }

        return canonicalReference;
    }

    private IEnumerable<ParentReferencePair> GetParentReferencePairs(PlatformKey dependencyKey)
    {
        PlatformEntry parentEntry = dependencyGraph.Platforms[dependencyKey];
        RepositoryLocation targetLocation = registryTarget.GetRepositoryLocation(parentEntry.Repo);

        foreach (ImageReference manifestReference in parentEntry.GetPlatformReferences())
        {
            yield return new ParentReferencePair(
                CanonicalReference: DockerImageReference.Normalize(manifestReference.ToString()),
                TargetReference: DockerImageReference.Normalize(targetLocation.WithTag(manifestReference.Tag)));
        }
    }
}

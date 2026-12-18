// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

/// <summary>
/// Maps DependsOn parent image references from their Docker-normalized canonical manifest
/// reference (using docker.io when the manifest omits a registry) to their normalized reference
/// in the target registry/repo-prefix.
/// </summary>
internal sealed class ParentImageReferenceMap(
    DependencyGraph dependencyGraph,
    RegistryTarget registryTarget)
{
    private readonly record struct ParentReferencePair(
        string CanonicalReference,
        string TargetReference);

    // Translates a recorded canonical parent reference to the target registry/repo-prefix.
    // Returns false for external base images (not DependsOn parents).
    // Assumes every DependsOn parent is published at registryTarget (which checkBaseImages also verifies).
    public bool TryMapCanonicalToTarget(
        PlatformKey platformKey,
        string canonicalReference,
        [NotNullWhen(true)] out string? targetReference)
    {
        foreach (PlatformKey dependencyKey in dependencyGraph.Dependencies[platformKey])
        {
            foreach (ParentReferencePair pair in GetParentReferencePairs(dependencyKey))
            {
                if (string.Equals(pair.CanonicalReference, canonicalReference, StringComparison.Ordinal))
                {
                    targetReference = pair.TargetReference;
                    return true;
                }
            }
        }

        targetReference = null;
        return false;
    }

    public static HashSet<string> GetCanonicalParentReferences(
        DependencyGraph dependencyGraph,
        PlatformKey platformKey)
    {
        HashSet<string> references = [];
        foreach (PlatformKey dependencyKey in dependencyGraph.Dependencies[platformKey])
        {
            PlatformEntry parentEntry = dependencyGraph.Platforms[dependencyKey];
            foreach (string canonicalReference in GetCanonicalReferences(parentEntry))
            {
                references.Add(canonicalReference);
            }
        }

        return references;
    }

    private IEnumerable<ParentReferencePair> GetParentReferencePairs(PlatformKey dependencyKey)
    {
        PlatformEntry parentEntry = dependencyGraph.Platforms[dependencyKey];
        RepositoryLocation targetLocation = registryTarget.GetRepositoryLocation(parentEntry.Repo);

        foreach (ImageReference manifestReference in parentEntry.GetPlatformReferences())
        {
            yield return new ParentReferencePair(
                CanonicalReference: ImageName.Normalize(manifestReference.ToString()),
                TargetReference: ImageName.Normalize(targetLocation.WithTag(manifestReference.Tag)));
        }
    }

    private static IEnumerable<string> GetCanonicalReferences(PlatformEntry platformEntry) =>
        platformEntry.GetPlatformReferences()
            .Select(manifestReference => ImageName.Normalize(manifestReference.ToString()));
}

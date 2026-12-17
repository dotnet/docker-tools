// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics.CodeAnalysis;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed record MirrorRegistry
{
    public MirrorRegistry(string prefix)
    {
        string mirrorPrefix = prefix.Trim().TrimEnd('/').ToLowerInvariant();
        if (string.IsNullOrEmpty(mirrorPrefix))
        {
            throw new ArgumentException("Mirror registry prefix must not be empty.", nameof(prefix));
        }

        Prefix = $"{mirrorPrefix}/";
    }

    public string Prefix { get; }

    public bool TryGetMirroredReference(
        string canonicalReference,
        string? manifestRegistry,
        [NotNullWhen(true)] out string? mirroredReference)
    {
        ImageName canonicalImageName = ImageName.ParseNormalized(canonicalReference);
        bool isManifestRegistry = manifestRegistry is not null
            && string.Equals(canonicalImageName.Registry, manifestRegistry, StringComparison.OrdinalIgnoreCase);

        if (isManifestRegistry)
        {
            mirroredReference = null;
            return false;
        }

        string normalizedReference = canonicalImageName.ToString();
        bool isDockerHub = string.Equals(
            canonicalImageName.Registry,
            DockerHelper.DockerHubRegistry,
            StringComparison.OrdinalIgnoreCase);

        string mirroredPath = isDockerHub
            ? DockerHelper.TrimRegistry(tag: normalizedReference, registry: canonicalImageName.Registry)
            : normalizedReference;

        mirroredReference = $"{Prefix}{mirroredPath}";
        return true;
    }
}

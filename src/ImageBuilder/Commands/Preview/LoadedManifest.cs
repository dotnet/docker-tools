// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed record LoadedManifest(Manifest Manifest, string FilePath, string BaseDirectory)
{
    public static LoadedManifest Load(string manifestPath)
    {
        string fullManifestPath = Path.GetFullPath(manifestPath);
        string baseDirectory = Path.GetDirectoryName(fullManifestPath)
            ?? throw new InvalidOperationException($"Could not determine directory for manifest '{fullManifestPath}'.");

        Manifest manifest = ManifestSerializer.Load(fullManifestPath);
        return new LoadedManifest(manifest, fullManifestPath, baseDirectory);
    }

    public string ResolvePath(string relativePath) =>
        Path.GetFullPath(relativePath, BaseDirectory);
}

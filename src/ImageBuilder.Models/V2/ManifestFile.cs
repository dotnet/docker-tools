// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.DotNet.ImageBuilder.Models.V2;

public sealed record ManifestFile
{
    public ManifestFile(string filePath, Manifest manifest)
    {
        string fullPath = Path.GetFullPath(filePath);

        Directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException(
                message: $"Could not determine directory for manifest '{fullPath}'.",
                paramName: nameof(filePath));

        Manifest = manifest;
    }

    public string Directory { get; }

    public Manifest Manifest { get; }

    public string GetDockerfilePath(ImagePlatform platform) =>
        Path.GetFullPath(path: platform.DockerfilePath, basePath: Directory);
}

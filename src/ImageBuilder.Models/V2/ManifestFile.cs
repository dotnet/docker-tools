// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.DotNet.ImageBuilder.Models.V2;

public sealed record ManifestFile
{
    public ManifestFile(string filePath, Manifest manifest)
    {
        FilePath = Path.GetFullPath(filePath);
        Directory = Path.GetDirectoryName(FilePath)
            ?? throw new ArgumentException(
                message: $"Could not determine directory for manifest '{FilePath}'.",
                paramName: nameof(filePath));
        Manifest = manifest;
    }

    public string FilePath { get; }

    public string Directory { get; }

    public Manifest Manifest { get; }

    public string GetDockerfilePath(ImagePlatform platform) =>
        Path.GetFullPath(path: platform.DockerfilePath, basePath: Directory);

    public string GetReadmePath(Readme readme) =>
        Path.GetFullPath(path: readme.FilePath, basePath: Directory);
}

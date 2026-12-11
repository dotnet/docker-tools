// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal static class ImageArtifactDetailsIO
{
    public static FileInfo WriteFile(ImageArtifactDetails artifactDetails, string filePath)
    {
        FileInfo outputFile = new(filePath);
        outputFile.Directory?.Create();

        string json = ImageArtifactDetailsSerializer.Serialize(artifactDetails);
        File.WriteAllText(path: outputFile.FullName, contents: json);
        outputFile.Refresh();
        return outputFile;
    }
}

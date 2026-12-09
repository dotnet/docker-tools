// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.DotNet.DockerTools.Common;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal static class ImageArtifactDetailsIO
{
    public static IReadOnlyList<string> FindJsonFiles(string directoryPath)
    {
        string fullDirectoryPath = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(fullDirectoryPath))
        {
            throw new DirectoryNotFoundException($"Input directory not found: '{directoryPath}'.");
        }

        string[] filePaths = Directory
            .EnumerateFiles(path: fullDirectoryPath, searchPattern: "*.json", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToArray();

        if (filePaths.Length == 0)
        {
            throw new FileNotFoundException($"No JSON image artifact details files were found in '{directoryPath}'.");
        }

        return filePaths;
    }

    public static IReadOnlyList<ImageArtifactDetails> LoadFiles(IReadOnlyList<string> filePaths)
    {
        Result<IReadOnlyList<ImageArtifactDetails>, Errors<ArtifactLoadFailure>> loadResult =
            filePaths.TraverseAll(LoadFile);

        return loadResult switch
        {
            IReadOnlyList<ImageArtifactDetails> artifactDetails => artifactDetails,

            Errors<ArtifactLoadFailure> errors => throw new InvalidDataException($"""
                Failed to load {errors.Items.Count} image artifact details file(s):
                {string.Join(Environment.NewLine, errors.Items.Select(failure =>
                    $"- {failure.FilePath}: {failure.Exception.Message}"))}
                """),
        };
    }

    public static FileInfo WriteFile(ImageArtifactDetails artifactDetails, string filePath)
    {
        FileInfo outputFile = new(filePath);
        outputFile.Directory?.Create();

        string json = ImageArtifactDetailsSerializer.Serialize(artifactDetails);
        File.WriteAllText(path: outputFile.FullName, contents: json);
        outputFile.Refresh();
        return outputFile;
    }

    private static Result<ImageArtifactDetails, ArtifactLoadFailure> LoadFile(string filePath)
    {
        try
        {
            return ImageArtifactDetailsSerializer.Load(filePath);
        }
        catch (Exception ex) when (
            ex is IOException
            or UnauthorizedAccessException
            or JsonException
            or InvalidDataException)
        {
            return new ArtifactLoadFailure(filePath, ex);
        }
    }

    private sealed record ArtifactLoadFailure(string FilePath, Exception Exception);
}

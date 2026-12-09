// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
        List<ImageArtifactDetails> artifactDetails = [];
        List<string> failures = [];

        foreach (string filePath in filePaths)
        {
            try
            {
                artifactDetails.Add(ImageArtifactDetailsSerializer.Load(filePath));
            }
            catch (Exception ex) when (
                ex is IOException
                or UnauthorizedAccessException
                or JsonException
                or InvalidDataException)
            {
                failures.Add($"- {filePath}: {ex.Message}");
            }
        }

        if (failures.Count > 0)
        {
            throw new InvalidDataException($"""
                Failed to load {failures.Count} image artifact details file(s):
                {string.Join(Environment.NewLine, failures)}
                """);
        }

        return artifactDetails;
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
}

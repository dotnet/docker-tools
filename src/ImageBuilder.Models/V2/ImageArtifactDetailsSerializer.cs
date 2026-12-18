// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;

namespace Microsoft.DotNet.ImageBuilder.Models.V2;

public static class ImageArtifactDetailsSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = ManifestSerializer.JsonOptions;

    public static ImageArtifactDetails Load(string filePath)
    {
        string json = File.ReadAllText(filePath);
        ImageArtifactDetails details = JsonSerializer.Deserialize<ImageArtifactDetails>(json, JsonOptions)
            ?? throw new ImageBuilderConfigurationException($"{filePath}: the image artifact details must not be null.");

        List<string> errors = Validate(details);
        if (errors.Count > 0)
        {
            throw new ImageBuilderConfigurationException(
                $"{filePath} has {errors.Count} error(s):{Environment.NewLine}{string.Join(Environment.NewLine, errors)}");
        }

        return details;
    }

    public static string Serialize(ImageArtifactDetails details) => JsonSerializer.Serialize(details, JsonOptions);

    /// <summary>
    /// Loads every image artifact details JSON file under <paramref name="directoryPath"/> and merges them.
    /// </summary>
    public static ImageArtifactDetails LoadAndMerge(string directoryPath) =>
        ImageArtifactDetails.Merge(FindJsonFiles(directoryPath).Select(Load));

    private static string[] FindJsonFiles(string directoryPath)
    {
        string fullDirectoryPath = Path.GetFullPath(directoryPath);
        string[] jsonFilePaths = Directory
            .EnumerateFiles(fullDirectoryPath, "*.json", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToArray();

        if (jsonFilePaths.Length == 0)
        {
            throw new ImageBuilderConfigurationException(
                $"No JSON image artifact details files were found in '{fullDirectoryPath}'.");
        }

        return jsonFilePaths;
    }

    public static FileInfo Save(ImageArtifactDetails details, string filePath)
    {
        FileInfo outputFile = new(filePath);
        outputFile.Directory?.Create();

        string json = Serialize(details);
        File.WriteAllText(path: outputFile.FullName, contents: json);
        outputFile.Refresh();
        return outputFile;
    }

    private static List<string> Validate(ImageArtifactDetails details)
    {
        List<string> errors = [];

        foreach (string key in details.Manifests.Keys.Where(key => !PlatformKey.TryParse(key, out _)))
        {
            errors.Add($"{nameof(ImageManifest)} key '{key}' is not a valid platform key (expected '{PlatformKey.Format}').");
        }

        foreach (string key in details.Indexes.Keys.Where(key => !ImageKey.TryParse(key, out _)))
        {
            errors.Add($"{nameof(ImageIndex)} key '{key}' is not a valid image key (expected '{ImageKey.Format}').");
        }

        HashSet<string> manifestDigests = details.Manifests.Values
            .Select(manifest => manifest.Digest)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        foreach ((string key, ImageIndex index) in details.Indexes)
        {
            IEnumerable<string> unknownDigests = index.Manifests
                .Where(digest => !manifestDigests.Contains(digest));

            foreach (string digest in unknownDigests)
            {
                errors.Add($"{nameof(ImageIndex)} '{key}' lists '{digest}', which is not the digest of any {nameof(ImageManifest)}.");
            }
        }

        return errors;
    }
}

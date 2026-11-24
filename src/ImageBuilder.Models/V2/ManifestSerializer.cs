// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.DotNet.ImageBuilder.Models.V2;

public static class ManifestSerializer
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new PlatformKeyJsonConverter() },
    };

    public static ManifestFile Load(string filePath)
    {
        string fullPath = Path.GetFullPath(filePath);
        string json = File.ReadAllText(fullPath);
        Manifest manifest = JsonSerializer.Deserialize<Manifest>(json, JsonOptions)
            ?? throw new InvalidDataException($"{fullPath}: the manifest must not be null.");

        List<string> errors = Validate(manifest);
        if (errors.Count > 0)
        {
            string errorList = string.Join(Environment.NewLine, errors);
            throw new InvalidDataException(
                $"{fullPath} has {errors.Count} error(s):{Environment.NewLine}{errorList}");
        }

        return new ManifestFile(fullPath, manifest);
    }

    public static string Serialize(Manifest manifest) => JsonSerializer.Serialize(manifest, JsonOptions);

    private static List<string> Validate(Manifest manifest)
    {
        List<string> errors = [];

        IEnumerable<Repo> nonNullRepos = manifest.Repos.Values.Where(repo => repo is not null);
        IEnumerable<Image> nonNullImages = nonNullRepos
            .SelectMany(repo => repo.Images.Values)
            .Where(image => image is not null);

        IEnumerable<string> keyParts = manifest.Repos.Keys
            .Concat(nonNullRepos.SelectMany(repo => repo.Images.Keys))
            .Concat(nonNullImages.SelectMany(image => image.Platforms.Keys));

        IEnumerable<string> invalidKeyParts = keyParts
            .Where(keyPart => !KeyPatterns.Part.IsMatch(keyPart))
            .Distinct();

        foreach (string keyPart in invalidKeyParts)
        {
            errors.Add($"Key '{keyPart}' must be {KeyPatterns.Description}.");
        }

        ValidateEntries(manifest, errors);

        IEnumerable<IGrouping<string, Repo>> reposByName = nonNullRepos
            .Where(repo => !IsBlankOrHasWhitespace(repo.Name))
            .GroupBy(repo => repo.Name);

        foreach (IGrouping<string, Repo> reposWithName in reposByName)
        {
            IEnumerable<string> duplicateTags = reposWithName
                .SelectMany(repo => repo.Images.Values)
                .Where(image => image is not null)
                .SelectMany(GetTags)
                .Where(tag => !IsBlankOrHasWhitespace(tag))
                .GroupBy(tag => tag)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key);

            foreach (string tag in duplicateTags)
            {
                errors.Add($"Tag '{reposWithName.Key}:{tag}' is listed more than once.");
            }
        }

        return errors;
    }

    private static void ValidateEntries(Manifest manifest, List<string> errors)
    {
        if (manifest.Registry is not null && IsBlankOrHasWhitespace(manifest.Registry))
        {
            errors.Add($"Manifest registry '{manifest.Registry}' must be non-empty and contain no whitespace.");
        }

        foreach ((string repoKey, Repo repo) in manifest.Repos)
        {
            if (repo is null)
            {
                errors.Add($"Repo '{repoKey}' must not be null.");
                continue;
            }

            if (IsBlankOrHasWhitespace(repo.Name))
            {
                errors.Add($"Repo '{repoKey}' name '{repo.Name}' must be non-empty and contain no whitespace.");
            }

            for (int i = 0; i < repo.Readmes.Length; i++)
            {
                Readme readme = repo.Readmes[i];
                if (readme is null)
                {
                    errors.Add($"Repo '{repoKey}' readme at index {i} must not be null.");
                }
                else if (string.IsNullOrWhiteSpace(readme.FilePath))
                {
                    errors.Add($"Repo '{repoKey}' readme at index {i} must have a non-empty filePath.");
                }
            }

            foreach ((string imageKey, Image image) in repo.Images)
            {
                ImageKey fullImageKey = new(repoKey, imageKey);
                if (image is null)
                {
                    errors.Add($"Image '{fullImageKey}' must not be null.");
                    continue;
                }

                for (int i = 0; i < image.SharedTags.Length; i++)
                {
                    if (IsBlankOrHasWhitespace(image.SharedTags[i]))
                    {
                        errors.Add($"Image '{fullImageKey}' sharedTag at index {i} must be non-empty and contain no whitespace.");
                    }
                }

                foreach ((string platformName, ImagePlatform platform) in image.Platforms)
                {
                    PlatformKey platformKey = new(repoKey, imageKey, platformName);
                    if (platform is null)
                    {
                        errors.Add($"Platform '{platformKey}' must not be null.");
                        continue;
                    }

                    if (IsBlankOrHasWhitespace(platform.Platform))
                    {
                        errors.Add($"Platform '{platformKey}' platform '{platform.Platform}' must be non-empty and contain no whitespace.");
                    }

                    if (string.IsNullOrWhiteSpace(platform.DockerfilePath))
                    {
                        errors.Add($"Platform '{platformKey}' must have a non-empty dockerfilePath.");
                    }

                    for (int i = 0; i < platform.Tags.Length; i++)
                    {
                        if (IsBlankOrHasWhitespace(platform.Tags[i]))
                        {
                            errors.Add($"Platform '{platformKey}' tag at index {i} must be non-empty and contain no whitespace.");
                        }
                    }
                }
            }
        }
    }

    private static bool IsBlankOrHasWhitespace(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Any(char.IsWhiteSpace);

    private static IEnumerable<string> GetTags(Image image) =>
        image.Platforms.Values
            .Where(platform => platform is not null)
            .SelectMany(platform => platform.Tags)
            .Concat(image.SharedTags);
}

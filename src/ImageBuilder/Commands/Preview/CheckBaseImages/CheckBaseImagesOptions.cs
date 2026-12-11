// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.CheckBaseImages;

internal sealed record CheckBaseImagesOptions(
    string ManifestFilePath,
    PlatformKey[] SelectedPlatformKeys,
    string? RegistryOverride,
    string RepoPrefix)
{
    private static readonly Argument<string> ManifestArgument = new("Manifest")
    {
        Description = "Path to the manifest file"
    };

    private static readonly Option<PlatformKey[]> KeyOption = PreviewCliOptions.CreatePlatformKeyOption(
        $"(Repeatable) Platform key(s) to check ({PlatformKey.Format}). Run `list` to see available keys."
        + " If omitted, all platforms in the manifest will be checked.");

    public static readonly Option<string?> RegistryOverrideOption = new("--registry-override")
    {
        Description = "Registry to check images in instead of the manifest registry"
    };

    private static readonly Option<string?> RepoPrefixOption = new("--repo-prefix")
    {
        Description = "Prefix to add to repository names when checking"
    };

    public static IEnumerable<Argument> GetCliArguments() =>
    [
        ManifestArgument
    ];

    public static IEnumerable<Option> GetCliOptions() =>
    [
        KeyOption,
        RegistryOverrideOption,
        RepoPrefixOption
    ];

    public static CheckBaseImagesOptions Parse(ParseResult parseResult) =>
        new(
            ManifestFilePath: parseResult.GetRequiredValue(ManifestArgument),
            SelectedPlatformKeys: parseResult.GetValue(KeyOption) ?? [],
            RegistryOverride: parseResult.GetValue(RegistryOverrideOption),
            RepoPrefix: parseResult.GetValue(RepoPrefixOption) ?? string.Empty);
}

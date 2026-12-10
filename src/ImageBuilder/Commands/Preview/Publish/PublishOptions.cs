// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal sealed record PublishOptions(
    string ManifestFilePath,
    string InputDirectoryPath,
    string? RegistryOverride,
    string RepoPrefix,
    string? OutputFilePath)
{
    private static readonly Argument<string> ManifestArgument = new("Manifest")
    {
        Description = "Path to the manifest file"
    };

    private static readonly Option<string> InputOption = new("--input")
    {
        Description = "Directory containing the V2 image artifact details JSON files",
        Required = true,
    };

    public static readonly Option<string?> RegistryOverrideOption = new("--registry-override")
    {
        Description = "Destination registry to publish images to instead of the manifest registry"
    };

    private static readonly Option<string?> RepoPrefixOption = new("--repo-prefix")
    {
        Description = "Prefix to add to destination repository names when publishing"
    };

    private static readonly Option<string?> OutputOption = new("--output")
    {
        Description = "Path to write the published V2 image artifact details JSON file"
    };

    public static IEnumerable<Argument> GetCliArguments() =>
    [
        ManifestArgument
    ];

    public static IEnumerable<Option> GetCliOptions() =>
    [
        InputOption,
        RegistryOverrideOption,
        RepoPrefixOption,
        OutputOption
    ];

    public static PublishOptions Parse(ParseResult parseResult) =>
        new(
            ManifestFilePath: parseResult.GetRequiredValue(ManifestArgument),
            InputDirectoryPath: parseResult.GetRequiredValue(InputOption),
            RegistryOverride: parseResult.GetValue(RegistryOverrideOption),
            RepoPrefix: parseResult.GetValue(RepoPrefixOption) ?? string.Empty,
            OutputFilePath: parseResult.GetValue(OutputOption));
}

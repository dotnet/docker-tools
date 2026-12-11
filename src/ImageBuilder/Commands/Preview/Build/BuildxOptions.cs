// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Linq;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed record BuildxOptions(
    string ManifestFilePath,
    PlatformKey[] SelectedPlatformKeys,
    bool IncludeDependencies,
    bool NoCache,
    bool Push,
    string? RegistryOverride,
    string RepoPrefix,
    string? OutputFilePath,
    IReadOnlyDictionary<string, string> BuildArgs,
    string[] DockerBuildOptions)
{
    private static readonly Argument<string> ManifestArgument = new("Manifest")
    {
        Description = "Path to the manifest file"
    };

    public static readonly Option<PlatformKey[]> KeyOption = new("--key")
    {
        Description = $"(Repeatable) Platform key(s) to build ({PlatformKey.Format}). Run `list` to see available keys."
            + $" If omitted, all platforms matching the local container runtime's platform will be built.",
        CustomParser = ParsePlatformKeys
    };

    private static readonly Option<bool> IncludeDependenciesOption = new("--include-dependencies")
    {
        Description = "Include transitive upstream dependencies of the selected keys"
    };

    private static readonly Option<bool> NoCacheOption = new("--no-cache")
    {
        Description = "Pass --no-cache to docker build"
    };

    private static readonly Option<bool> PushOption = new("--push")
    {
        Description = "Push built images to a registry"
    };

    public static readonly Option<string?> RegistryOverrideOption = new("--registry-override")
    {
        Description = "Registry to push images to instead of the manifest registry"
    };

    private static readonly Option<string?> RepoPrefixOption = new("--repo-prefix")
    {
        Description = "Prefix to add to repository names when pushing"
    };

    private static readonly Option<string?> OutputOption = new("--output")
    {
        Description = "Path to write the V2 image artifact details JSON file"
    };

    private static readonly Option<Dictionary<string, string>> BuildArgsOption =
        CliHelper.CreateDictionaryOption(
            optionName: "--build-arg",
            description: "Build argument to pass to the Dockerfiles (<name>=<value>)");

    private static readonly Option<string[]> DockerBuildOption = new("--build-option")
    {
        Description = "(Repeatable) Additional arguments to pass directly to docker build."
            + " Quote values containing spaces.",
        AllowMultipleArgumentsPerToken = true
    };

    public static IEnumerable<Argument> GetCliArguments() =>
    [
        ManifestArgument
    ];

    public static IEnumerable<Option> GetCliOptions() =>
    [
        KeyOption,
        IncludeDependenciesOption,
        NoCacheOption,
        PushOption,
        RegistryOverrideOption,
        RepoPrefixOption,
        OutputOption,
        BuildArgsOption,
        DockerBuildOption
    ];

    public static BuildxOptions Parse(ParseResult parseResult) =>
        new(
            ManifestFilePath: parseResult.GetRequiredValue(ManifestArgument),
            SelectedPlatformKeys: parseResult.GetValue(KeyOption) ?? [],
            IncludeDependencies: parseResult.GetValue(IncludeDependenciesOption),
            NoCache: parseResult.GetValue(NoCacheOption),
            Push: parseResult.GetValue(PushOption),
            RegistryOverride: parseResult.GetValue(RegistryOverrideOption),
            RepoPrefix: parseResult.GetValue(RepoPrefixOption) ?? string.Empty,
            OutputFilePath: parseResult.GetValue(OutputOption),
            BuildArgs: parseResult.GetValue(BuildArgsOption) ?? [],
            DockerBuildOptions:
                (parseResult.GetValue(DockerBuildOption) ?? [])
                .Where(option => !string.IsNullOrWhiteSpace(option))
                .SelectMany(CommandLineParser.SplitCommandLine)
                .ToArray());

    private static PlatformKey[] ParsePlatformKeys(ArgumentResult argumentResult)
    {
        List<PlatformKey> keys = [];

        foreach (Token token in argumentResult.Tokens)
        {
            if (PlatformKey.TryParse(token.Value, out PlatformKey key))
            {
                keys.Add(key);
            }
            else
            {
                argumentResult.AddError(
                    $"'{token.Value}' is not a valid platform key (expected '{PlatformKey.Format}').");
            }
        }

        return keys.ToArray();
    }
}

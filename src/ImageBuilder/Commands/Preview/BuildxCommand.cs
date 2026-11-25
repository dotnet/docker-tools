// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.IO;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public class BuildxCommand(DockerImageBuilder dockerImageBuilder) : ICommand
{
    private static readonly Argument<string> ManifestArgument = new("Manifest")
    {
        Description = "Path to the manifest file"
    };

    private static readonly Option<PlatformKey[]> KeyOption = new("--key")
    {
        Description = $"Platform key to build ({PlatformKey.Format}). Repeatable; builds locally buildable platforms if omitted.",
        CustomParser = ParseKeyOption
    };

    private static readonly Option<bool> IncludeDependenciesOption = new("--include-dependencies")
    {
        Description = "Include transitive upstream dependencies of the selected keys"
    };

    private static readonly Option<bool> DryRunOption = new("--dry-run")
    {
        Description = "Log the docker build commands without executing them"
    };

    public Command GetCliCommand()
    {
        Command command = new(
            name: "buildx",
            description: "Experimental build command for V2 manifests (preview)")
        {
            ManifestArgument,
            KeyOption,
            IncludeDependenciesOption,
            DryRunOption
        };

        command.SetAction((parseResult, cancellationToken) =>
        {
            string manifestPath = parseResult.GetRequiredValue(ManifestArgument);
            PlatformKey[] selectedKeys = parseResult.GetValue(KeyOption) ?? [];
            bool includeDependencies = parseResult.GetValue(IncludeDependenciesOption);
            bool isDryRun = parseResult.GetValue(DryRunOption);

            return ExecuteAsync(
                manifestPath,
                selectedKeys,
                includeDependencies: includeDependencies,
                isDryRun: isDryRun,
                cancellationToken);
        });

        return command;
    }

    private async Task ExecuteAsync(
        string manifestPath,
        PlatformKey[] selectedKeys,
        bool includeDependencies,
        bool isDryRun,
        CancellationToken cancellationToken)
    {
        ManifestFile manifestFile = ManifestSerializer.Load(manifestPath);
        DependencyGraph graph = manifestFile.Manifest.CreateDependencyGraph();

        IEnumerable<PlatformKey> targetKeys = selectedKeys.Length > 0
            ? selectedKeys
            : await GetLocalPlatformKeysAsync(graph, cancellationToken);

        List<BuildStep> steps = GetBuildSteps(manifestFile, graph, targetKeys, includeDependencies);

        foreach (BuildStep step in steps)
        {
            await dockerImageBuilder.BuildAsync(step, isDryRun, cancellationToken);
        }
    }

    private static async Task<List<PlatformKey>> GetLocalPlatformKeysAsync(
        DependencyGraph graph,
        CancellationToken cancellationToken)
    {
        string localPlatform = await DockerImageBuilder.GetPlatformAsync(cancellationToken);
        List<PlatformKey> matchingKeys = [];

        foreach ((PlatformKey key, PlatformEntry entry) in graph.Platforms)
        {
            if (IsLocalPlatform(platform: entry.ImagePlatform.Platform, localPlatform: localPlatform))
            {
                matchingKeys.Add(key);
            }
        }

        if (matchingKeys.Count == 0)
        {
            throw new InvalidOperationException(
                $"No platforms in the manifest match the local Docker platform '{localPlatform}'. Specify --key to select platforms explicitly.");
        }

        return matchingKeys;
    }

    private static bool IsLocalPlatform(string platform, string localPlatform) =>
        platform.Equals(localPlatform, StringComparison.Ordinal)
        || platform.StartsWith($"{localPlatform}/", StringComparison.Ordinal);

    private static List<BuildStep> GetBuildSteps(
        ManifestFile manifestFile,
        DependencyGraph graph,
        IEnumerable<PlatformKey> platformKeys,
        bool includeDependencies)
    {
        List<PlatformKey> buildOrder = graph.GetBuildOrder(platformKeys, includeDependencies);
        List<BuildStep> steps = [];
        List<string> errors = [];

        foreach (PlatformKey key in buildOrder)
        {
            PlatformEntry platform = graph.Platforms[key];
            string dockerfilePath = manifestFile.GetDockerfilePath(platform.ImagePlatform);
            string? buildContextPath = Path.GetDirectoryName(dockerfilePath);

            if (!File.Exists(dockerfilePath) || buildContextPath is null)
            {
                errors.Add($"Dockerfile for platform '{key}' was not found: '{dockerfilePath}'.");
                continue;
            }

            ImageReference[] tags = [.. platform.GetPlatformReferences()];
            BuildStep step = new(
                Key: key,
                Platform: platform.ImagePlatform.Platform,
                DockerfilePath: dockerfilePath,
                BuildContextPath: buildContextPath,
                Tags: tags);

            steps.Add(step);
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"""
                Failed to create build plan:
                {string.Join(Environment.NewLine, errors)}
                """);
        }

        return steps;
    }

    private static PlatformKey[] ParseKeyOption(ArgumentResult argumentResult)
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

        return [.. keys];
    }
}

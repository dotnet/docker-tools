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
        Description = $"Platform key to build ({PlatformKey.Format}). Repeatable; builds all platforms if omitted.",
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
        List<BuildStep> steps = GetBuildSteps(manifestFile, selectedKeys, includeDependencies);

        foreach (BuildStep step in steps)
        {
            await dockerImageBuilder.BuildAsync(step, isDryRun, cancellationToken);
        }
    }

    private static List<BuildStep> GetBuildSteps(
        ManifestFile manifestFile,
        PlatformKey[] selectedKeys,
        bool includeDependencies)
    {
        DependencyGraph graph = manifestFile.Manifest.CreateDependencyGraph();
        IEnumerable<PlatformKey> platformKeys = selectedKeys.Length > 0 ? selectedKeys : graph.Platforms.Keys;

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

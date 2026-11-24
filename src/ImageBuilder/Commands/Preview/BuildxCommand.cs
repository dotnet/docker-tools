// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public class BuildxCommand(DockerImageBuilder dockerImageBuilder, ILogger<BuildxCommand> logger) : ICommand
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

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            string manifestPath = parseResult.GetRequiredValue(ManifestArgument);
            PlatformKey[] selectedKeys = parseResult.GetValue(KeyOption) ?? [];
            bool includeDependencies = parseResult.GetValue(IncludeDependenciesOption);
            bool isDryRun = parseResult.GetValue(DryRunOption);

            await ExecuteAsync(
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
        BuildPlan plan = BuildPlanner.CreatePlan(manifestFile, selectedKeys, includeDependencies);

        if (isDryRun)
        {
            LogDryRun(plan);
            return;
        }

        foreach (BuildWave wave in plan.Waves)
        {
            foreach (BuildStep step in wave.Steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await dockerImageBuilder.BuildAsync(step, cancellationToken);
            }
        }
    }

    private void LogDryRun(BuildPlan plan)
    {
        foreach (BuildWave wave in plan.Waves)
        {
            foreach (BuildStep step in wave.Steps)
            {
                string command = DockerImageBuilder.FormatCommand(step);
                logger.LogInformation("Dry run: {Command}", command);
            }
        }
    }

    private static PlatformKey[] ParseKeyOption(ArgumentResult argumentResult)
    {
        List<PlatformKey> parsedKeys = new(argumentResult.Tokens.Count);
        HashSet<string> seenRawKeys = new(StringComparer.Ordinal);
        List<string> errors = [];

        foreach (Token token in argumentResult.Tokens)
        {
            if (!seenRawKeys.Add(token.Value))
            {
                continue;
            }

            if (PlatformKey.TryParse(token.Value, out PlatformKey key))
            {
                parsedKeys.Add(key);
            }
            else
            {
                errors.Add($"'{token.Value}' is not a valid platform key (expected '{PlatformKey.Format}').");
            }
        }

        if (errors.Count > 0)
        {
            string errorList = string.Join(Environment.NewLine, errors);
            argumentResult.AddError(errorList);
            return [];
        }

        return [.. parsedKeys];
    }
}

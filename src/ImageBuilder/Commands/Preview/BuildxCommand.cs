// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public class BuildxCommand(TextWriter output) : ICommand
{
    private static readonly Argument<string> ManifestArgument = new("Manifest")
    {
        Description = "Path to the manifest file"
    };

    private static readonly Option<string[]> KeyOption = new("--key")
    {
        Description = $"Platform key to build ({PlatformKey.Format}). Repeatable; builds all platforms if omitted."
    };

    private static readonly Option<bool> IncludeDependenciesOption = new("--include-dependencies")
    {
        Description = "Include transitive upstream dependencies of the selected keys"
    };

    public Command GetCliCommand()
    {
        Command command = new("buildx", "Experimental build command for V2 manifests (preview)")
        {
            ManifestArgument,
            KeyOption,
            IncludeDependenciesOption
        };

        command.SetAction(parseResult =>
        {
            string manifestPath = parseResult.GetRequiredValue(ManifestArgument);
            string[] rawKeys = parseResult.GetValue(KeyOption) ?? [];
            bool includeDependencies = parseResult.GetValue(IncludeDependenciesOption);

            Execute(manifestPath, rawKeys, includeDependencies);
        });

        return command;
    }

    private void Execute(string manifestPath, string[] rawKeys, bool includeDependencies)
    {
        Manifest manifest = ManifestSerializer.Load(manifestPath);
        DependencyGraph graph = manifest.CreateDependencyGraph();

        IReadOnlyList<IReadOnlyList<PlatformKey>> waves =
            rawKeys.Length > 0
                ? graph.GetBuildWaves(ParseKeys(rawKeys, graph), includeDependencies)
                : graph.GetBuildWaves();

        for (int i = 0; i < waves.Count; i++)
        {
            output.WriteLine($"Wave {i + 1}:");
            foreach (PlatformKey key in waves[i])
            {
                output.WriteLine($"  {key}");
            }
        }
    }

    private static List<PlatformKey> ParseKeys(string[] rawKeys, DependencyGraph graph)
    {
        List<PlatformKey> parsedKeys = new(rawKeys.Length);
        List<string> errors = [];

        foreach (string rawKey in rawKeys.Distinct(StringComparer.Ordinal))
        {
            if (!PlatformKey.TryParse(rawKey, out PlatformKey key))
            {
                errors.Add($"'{rawKey}' is not a valid platform key (expected '{PlatformKey.Format}').");
            }
            else if (!graph.Dependencies.ContainsKey(key))
            {
                errors.Add($"Platform '{key}' is not in the manifest.");
            }
            else
            {
                parsedKeys.Add(key);
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"""
                Invalid --key value(s):
                {string.Join(Environment.NewLine, errors)}
                """);
        }

        return parsedKeys;
    }
}

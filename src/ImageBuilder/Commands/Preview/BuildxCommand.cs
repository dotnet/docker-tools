// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public class BuildxCommand(ILogger<BuildxCommand> logger) : ICommand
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
        Command command = new("buildx", "Experimental build command for V2 manifests (preview)")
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

            await ExecuteAsync(manifestPath, selectedKeys, includeDependencies, isDryRun, cancellationToken);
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
        string fullManifestPath = Path.GetFullPath(manifestPath);
        Manifest manifest = ManifestSerializer.Load(fullManifestPath);
        string manifestDirectory = Path.GetDirectoryName(fullManifestPath)
            ?? throw new InvalidOperationException($"Could not determine directory for manifest '{fullManifestPath}'.");

        DependencyGraph graph = manifest.CreateDependencyGraph();

        IReadOnlyList<IReadOnlyList<PlatformKey>> waves = selectedKeys.Length > 0
            ? graph.GetBuildWaves(selectedKeys, includeDependencies)
            : graph.GetBuildWaves();

        IEnumerable<PlatformKey> buildOrder = waves.SelectMany(wave => wave);
        List<ProcessStartInfo> buildCommands = CreateBuildCommands(buildOrder, graph.Platforms, manifestDirectory);

        foreach (ProcessStartInfo startInfo in buildCommands)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string arguments = string.Join(' ', startInfo.ArgumentList);
            if (isDryRun)
            {
                logger.LogInformation("Dry run: {FileName} {Arguments}", startInfo.FileName, arguments);
                continue;
            }

            logger.LogInformation("Running: {FileName} {Arguments}", startInfo.FileName, arguments);
            ProcessExitStatus exitStatus = await Process.RunAsync(startInfo, cancellationToken);
            if (exitStatus.Canceled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (exitStatus.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Command '{startInfo.FileName} {arguments}' failed with exit code {exitStatus.ExitCode}.");
            }
        }
    }

    private static List<ProcessStartInfo> CreateBuildCommands(
        IEnumerable<PlatformKey> buildOrder,
        IReadOnlyDictionary<PlatformKey, PlatformEntry> platforms,
        string manifestDirectory)
    {
        List<ProcessStartInfo> commands = [];
        List<string> errors = [];

        foreach (PlatformKey key in buildOrder)
        {
            PlatformEntry platform = platforms[key];
            string dockerfilePath = Path.GetFullPath(platform.ImagePlatform.DockerfilePath, manifestDirectory);
            string? buildContextPath = Path.GetDirectoryName(dockerfilePath);
            if (!File.Exists(dockerfilePath) || buildContextPath is null)
            {
                errors.Add($"Dockerfile for platform '{key}' was not found: '{dockerfilePath}'.");
                continue;
            }

            ProcessStartInfo startInfo = CreateBuildProcessStartInfo(platform, dockerfilePath, buildContextPath);
            commands.Add(startInfo);
        }

        if (errors.Count > 0)
        {
            string errorList = string.Join(Environment.NewLine, errors);
            throw new InvalidOperationException($"""
                Failed to prepare build commands:
                {errorList}
                """);
        }

        return commands;
    }

    private static ProcessStartInfo CreateBuildProcessStartInfo(
        PlatformEntry platform,
        string dockerfilePath,
        string buildContextPath)
    {
        ProcessStartInfo startInfo = new("docker");
        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add("--platform");
        startInfo.ArgumentList.Add(platform.ImagePlatform.Platform);

        foreach (ImageReference reference in platform.GetPlatformReferences())
        {
            string tag = reference.ToString();
            startInfo.ArgumentList.Add("-t");
            startInfo.ArgumentList.Add(tag);
        }

        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add(dockerfilePath);
        startInfo.ArgumentList.Add(buildContextPath);

        return startInfo;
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

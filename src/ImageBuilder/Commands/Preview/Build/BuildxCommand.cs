// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed class BuildxCommand(
    DockerCli dockerCli,
    DockerImageBuilder dockerImageBuilder) : ICommand
{
    public Command GetCliCommand()
    {
        Command command = new(name: "buildx", description: "Experimental build command for V2 manifests (preview)");
        command.AddOptions(BuildxOptions.GetCliArguments(), BuildxOptions.GetCliOptions());
        command.SetAction((parseResult, ct) => ExecuteAsync(BuildxOptions.Parse(parseResult), ct));
        return command;
    }

    private async Task ExecuteAsync(BuildxOptions options, CancellationToken cancellationToken)
    {
        ManifestFile manifestFile = ManifestSerializer.Load(options.ManifestFilePath);
        DependencyGraph dependencyGraph = manifestFile.Manifest.CreateDependencyGraph();

        IReadOnlyList<PlatformKey> orderedPlatformKeys =
            await SelectOrderedPlatformKeysAsync(dependencyGraph, options, cancellationToken);

        string? registry = RegistryTarget.GetRegistry(manifestFile.Manifest, options.RegistryOverride);

        RegistryTarget? pushTarget = null;
        if (options.Push)
        {
            string pushRegistry = registry
                ?? throw new ImageBuilderConfigurationException("No target registry is set."
                    + $" Specify {BuildxOptions.RegistryOverrideOption.Name} or set 'registry' in the manifest.");

            pushTarget = new RegistryTarget(registry: pushRegistry, repoPrefix: options.RepoPrefix);
        }

        Dictionary<PlatformKey, ImageManifest> builtManifests;
        await using (await dockerCli.LoginAsync(registry, cancellationToken))
        {
            builtManifests = await dockerImageBuilder.BuildAsync(
                manifestFile: manifestFile,
                dependencyGraph: dependencyGraph,
                orderedPlatformKeys: orderedPlatformKeys,
                buildArgOverrides: options.BuildArgs,
                noCache: options.NoCache,
                dockerBuildOptions: options.DockerBuildOptions,
                pushTarget: pushTarget,
                cancellationToken: cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(options.OutputFilePath))
        {
            Dictionary<string, ImageManifest> imageManifests = builtManifests.ToDictionary(
                pair => pair.Key.ToString(),
                pair => pair.Value);

            ImageArtifactDetails imageArtifactDetails = new() { Manifests = imageManifests };
            ImageArtifactDetailsSerializer.Save(imageArtifactDetails, options.OutputFilePath);
        }
    }

    private async Task<IReadOnlyList<PlatformKey>> SelectOrderedPlatformKeysAsync(
        DependencyGraph graph,
        BuildxOptions options,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<PlatformKey> targetKeys = options.SelectedPlatformKeys switch
        {
            [] => await GetAllKeysThatCanBuildLocallyAsync(graph, cancellationToken),
            _ => options.SelectedPlatformKeys,
        };

        return graph.GetBuildOrder(targetKeys, options.IncludeDependencies);
    }

    private async Task<IReadOnlyList<PlatformKey>> GetAllKeysThatCanBuildLocallyAsync(
        DependencyGraph graph,
        CancellationToken cancellationToken)
    {
        string localPlatform = await dockerCli.GetPlatformAsync(cancellationToken);

        // localPlatform is "<os>/<arch>" without a variant, e.g. "linux/amd64", "linux/arm64", or "windows/amd64".
        // Manifest platforms may include a variant. When localPlatform is "linux/arm64":
        //   "linux/arm64" -> match, "linux/arm64/v8" -> match, "linux/arm/v7" -> no, "linux/amd64" -> no.
        string variantPrefix = $"{localPlatform}/";

        PlatformKey[] matchingKeys =
            graph.Platforms
            .Where(pair =>
                pair.Value.ImagePlatform.Platform.Equals(localPlatform, StringComparison.Ordinal)
                || pair.Value.ImagePlatform.Platform.StartsWith(variantPrefix, StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .ToArray();

        if (matchingKeys.Length == 0)
        {
            throw new ImageBuilderConfigurationException(
                $"No platforms in the manifest match the local Docker platform '{localPlatform}'."
                + $" Specify {BuildxOptions.KeyOption.Name} to select platforms explicitly.");
        }

        return matchingKeys;
    }
}

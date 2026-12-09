// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.DockerTools.Common;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed class BuildxCommand(
    RegistryAuthenticator registryAuthenticator,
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
        IReadOnlyList<PlatformEntry> platformEntries =
            await SelectPlatformsAsync(dependencyGraph, options, cancellationToken);

        Result<IReadOnlyList<BuildStep>, MissingDockerfiles> buildStepsResult =
            CreateBuildSteps(manifestFile, platformEntries, options.BuildArgs);

        IReadOnlyList<BuildStep> buildSteps = buildStepsResult switch
        {
            IReadOnlyList<BuildStep> steps => steps,
            MissingDockerfiles missing => throw new FileNotFoundException($"""
                Missing Dockerfile(s):
                {string.Join(Environment.NewLine, missing.DockerfilePaths)}
                """),
        };

        RegistryTarget? pushTarget = null;
        if (options.Push)
        {
            string pushRegistry = manifestFile.Manifest.GetRegistry(options.RegistryOverride)
                ?? throw new InvalidOperationException("No target registry is set."
                    + $" Specify {BuildxOptions.RegistryOverrideOption.Name} or set 'registry' in the manifest.");

            EnsureAllPlatformsHaveTags(buildSteps);
            pushTarget = new RegistryTarget(registry: pushRegistry, repoPrefix: options.RepoPrefix);
        }

        Dictionary<string, ImageManifest> imageManifests =
            await BuildImagesAsync(manifestFile.Manifest, buildSteps, options, cancellationToken);

        if (pushTarget is not null)
        {
            imageManifests = await PushImagesAsync(buildSteps, pushTarget, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(options.OutputFilePath))
        {
            ImageArtifactDetails imageArtifactDetails = new() { Manifests = imageManifests };
            ImageArtifactDetailsIO.WriteFile(imageArtifactDetails, options.OutputFilePath);
        }
    }

    private async Task<IReadOnlyList<PlatformEntry>> SelectPlatformsAsync(
        DependencyGraph graph,
        BuildxOptions options,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<PlatformKey> targetKeys = options.SelectedPlatformKeys switch
        {
            [] => await GetAllKeysThatCanBuildLocallyAsync(graph, cancellationToken),
            _ => EnsureKeysAreInGraph(graph, options.SelectedPlatformKeys),
        };

        return graph
            .GetBuildOrder(targetKeys, options.IncludeDependencies)
            .Select(key => graph.Platforms[key])
            .ToList();
    }

    private static PlatformKey[] EnsureKeysAreInGraph(DependencyGraph graph, PlatformKey[] selectedPlatformKeys)
    {
        PlatformKey[] unknownKeys = selectedPlatformKeys
            .Where(key => !graph.Platforms.ContainsKey(key))
            .Distinct()
            .ToArray();

        if (unknownKeys.Length > 0)
        {
            throw new InvalidOperationException($"""
                Unknown platform key(s):
                {string.Join(Environment.NewLine, unknownKeys.Select(key =>
                    $"Platform '{key}' is not in the manifest."))}
                """);
        }

        return selectedPlatformKeys;
    }

    private async Task<Dictionary<string, ImageManifest>> BuildImagesAsync(
        Manifest manifest,
        IReadOnlyList<BuildStep> buildSteps,
        BuildxOptions options,
        CancellationToken cancellationToken)
    {
        string? registry = manifest.GetRegistry(options.RegistryOverride);
        await using IAsyncDisposable _ = await registryAuthenticator.LoginAsync(registry, cancellationToken);

        return await buildSteps
            .ToAsyncEnumerable()
            .Select(async (buildStep, ct) => (
                Key: buildStep.Key.ToString(),
                Manifest: await dockerImageBuilder.BuildAsync(
                    buildStep,
                    options.NoCache,
                    options.DockerBuildOptions,
                    ct)))
            .ToDictionaryAsync(pair => pair.Key, pair => pair.Manifest, cancellationToken: cancellationToken);
    }

    private async Task<Dictionary<string, ImageManifest>> PushImagesAsync(
        IReadOnlyList<BuildStep> buildSteps,
        RegistryTarget pushTarget,
        CancellationToken cancellationToken)
    {
        // Log in again before pushing to refresh any token that may have expired during a long build.
        await using IAsyncDisposable _ = await registryAuthenticator.LoginAsync(pushTarget.Registry, cancellationToken);

        return await buildSteps
            .ToAsyncEnumerable()
            .Select(async (step, ct) => (
                Key: step.Key.ToString(),
                Manifest: await dockerImageBuilder.PushAsync(step, pushTarget, ct)))
            .ToDictionaryAsync(pair => pair.Key, pair => pair.Manifest, cancellationToken: cancellationToken);
    }

    private static void EnsureAllPlatformsHaveTags(IReadOnlyList<BuildStep> buildSteps)
    {
        PlatformKey[] untaggedKeys = buildSteps
            .Where(step => step.ImageReferences.Count == 0)
            .Select(step => step.Key)
            .ToArray();

        if (untaggedKeys.Length > 0)
        {
            throw new InvalidOperationException($"""
                Cannot push images:
                {string.Join(Environment.NewLine, untaggedKeys.Select(key =>
                    $"Platform '{key}' has no tags. Pushing manifests by digest"
                    + " without a tag is not supported by the Docker CLI."))}
                """);
        }
    }

    private async Task<IReadOnlyList<PlatformKey>> GetAllKeysThatCanBuildLocallyAsync(
        DependencyGraph graph,
        CancellationToken cancellationToken)
    {
        string localPlatform = await dockerImageBuilder.GetPlatformAsync(cancellationToken);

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
            throw new InvalidOperationException(
                $"No platforms in the manifest match the local Docker platform '{localPlatform}'."
                + $" Specify {BuildxOptions.KeyOption.Name} to select platforms explicitly.");
        }

        return matchingKeys;
    }

    private static Result<IReadOnlyList<BuildStep>, MissingDockerfiles> CreateBuildSteps(
        ManifestFile manifestFile,
        IReadOnlyList<PlatformEntry> platformEntries,
        IReadOnlyDictionary<string, string> dockerBuildArgs)
    {
        List<BuildStep> buildSteps = [];
        List<string> missingDockerfilePaths = [];

        foreach (PlatformEntry platformEntry in platformEntries)
        {
            string dockerfileFilePath = manifestFile.GetDockerfilePath(platformEntry.ImagePlatform);
            string? buildContextDirectoryPath = Path.GetDirectoryName(dockerfileFilePath);

            if (!File.Exists(dockerfileFilePath) || buildContextDirectoryPath is null)
            {
                missingDockerfilePaths.Add(dockerfileFilePath);
                continue;
            }

            buildSteps.Add(new BuildStep(
                Key: platformEntry.Key,
                Repository: platformEntry.Repo.Name,
                Platform: platformEntry.ImagePlatform.Platform,
                DockerfilePath: dockerfileFilePath,
                BuildContextPath: buildContextDirectoryPath,
                ImageReferences: [.. platformEntry.GetPlatformReferences()],
                BuildArgs: platformEntry.ImagePlatform.BuildArgs.WithOverrides(dockerBuildArgs)));
        }

        if (missingDockerfilePaths.Count > 0)
        {
            return new MissingDockerfiles(missingDockerfilePaths.Distinct());
        }

        return buildSteps;
    }

    private sealed record MissingDockerfiles(IEnumerable<string> DockerfilePaths);
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed class BuildxCommand(
    RegistryAuthenticator registryAuthenticator,
    DockerImageBuilder dockerImageBuilder,
    ImageInfoMetadataService imageInfoMetadataService) : ICommand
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

        IReadOnlyList<BuildStep> buildSteps =
            CreateBuildSteps(manifestFile, platformEntries, options.BuildArgs);

        string? registry = manifestFile.Manifest.GetRegistry(options.RegistryOverride);

        RegistryTarget? pushTarget = null;
        if (options.Push)
        {
            string pushRegistry = registry
                ?? throw new ImageBuilderConfigurationException("No target registry is set."
                    + $" Specify {BuildxOptions.RegistryOverrideOption.Name} or set 'registry' in the manifest.");

            EnsureAllPlatformsHaveTags(buildSteps);
            pushTarget = new RegistryTarget(registry: pushRegistry, repoPrefix: options.RepoPrefix);
        }

        Dictionary<PlatformKey, ImageManifest> builtManifests;
        await using (await registryAuthenticator.LoginAsync(registry, cancellationToken))
        {
            builtManifests = pushTarget is not null
                ? await BuildAndPushImagesAsync(dependencyGraph, buildSteps, pushTarget, options, cancellationToken)
                : await BuildLocalImagesAsync(buildSteps, options, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(options.OutputFilePath))
        {
            Dictionary<string, ImageManifest> imageManifests = builtManifests.ToDictionary(
                pair => pair.Key.ToString(),
                pair => pair.Value);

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
            _ => options.SelectedPlatformKeys,
        };

        return graph
            .GetBuildOrder(targetKeys, options.IncludeDependencies)
            .Select(key => graph.Platforms[key])
            .ToList();
    }

    private async Task<Dictionary<PlatformKey, ImageManifest>> BuildLocalImagesAsync(
        IReadOnlyList<BuildStep> buildSteps,
        BuildxOptions options,
        CancellationToken cancellationToken)
    {
        Dictionary<PlatformKey, ImageManifest> builtManifests = [];
        foreach (BuildStep buildStep in buildSteps)
        {
            builtManifests[buildStep.Key] = await dockerImageBuilder.BuildAsync(
                buildStep,
                noCache: options.NoCache,
                options.DockerBuildOptions,
                cancellationToken);
        }

        return builtManifests;
    }

    private async Task<Dictionary<PlatformKey, ImageManifest>> BuildAndPushImagesAsync(
        DependencyGraph dependencyGraph,
        IReadOnlyList<BuildStep> buildSteps,
        RegistryTarget pushTarget,
        BuildxOptions options,
        CancellationToken cancellationToken)
    {
        ParentImageReferenceMap parentReferenceMap = new(dependencyGraph, pushTarget);
        Dictionary<PlatformKey, ImageManifest> builtManifests = [];
        Dictionary<PlatformKey, string> pushedDigests = [];

        foreach (BuildStep buildStep in buildSteps)
        {
            IReadOnlyList<ParentImageRedirect> parentRedirects =
                parentReferenceMap.GetBuiltParentRedirects(buildStep.Key, pushedDigests);

            PushedImage pushedImage = await dockerImageBuilder.BuildAndPushAsync(
                buildStep,
                pushTarget,
                parentRedirects,
                noCache: options.NoCache,
                options.DockerBuildOptions,
                cancellationToken);

            builtManifests[buildStep.Key] = pushedImage.Manifest;
            pushedDigests[buildStep.Key] = pushedImage.Digest;

            if (pushedImage.BaseImages is not null)
            {
                await imageInfoMetadataService.AttachAsync(
                    pushedImage.DigestReference,
                    new ImageInfo(pushedImage.BaseImages),
                    cancellationToken);
            }
        }

        return builtManifests;
    }

    private static void EnsureAllPlatformsHaveTags(IReadOnlyList<BuildStep> buildSteps)
    {
        PlatformKey[] untaggedKeys = buildSteps
            .Where(step => step.ImageReferences.Count == 0)
            .Select(step => step.Key)
            .ToArray();

        if (untaggedKeys.Length > 0)
        {
            throw new ImageBuilderConfigurationException($"""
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
            throw new ImageBuilderConfigurationException(
                $"No platforms in the manifest match the local Docker platform '{localPlatform}'."
                + $" Specify {BuildxOptions.KeyOption.Name} to select platforms explicitly.");
        }

        return matchingKeys;
    }

    private static List<BuildStep> CreateBuildSteps(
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
                Repo: platformEntry.Repo,
                Platform: platformEntry.ImagePlatform.Platform,
                SupportsBuildKit: platformEntry.ImagePlatform.SupportsBuildKit,
                DockerfileFilePath: dockerfileFilePath,
                BuildContextDirectoryPath: buildContextDirectoryPath,
                ImageReferences: [.. platformEntry.GetPlatformReferences()],
                BuildArgs: platformEntry.ImagePlatform.BuildArgs.WithOverrides(dockerBuildArgs)));
        }

        if (missingDockerfilePaths.Count > 0)
        {
            throw new ImageBuilderConfigurationException($"""
                Missing Dockerfile(s):
                {string.Join(Environment.NewLine, missingDockerfilePaths.Distinct())}
                """);
        }

        return buildSteps;
    }
}

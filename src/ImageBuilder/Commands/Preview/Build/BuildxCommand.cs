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

        Dictionary<PlatformKey, BuildImageResult> buildResults =
            await BuildImagesAsync(registry, dependencyGraph, buildSteps, pushTarget, options, cancellationToken);

        Dictionary<string, ImageManifest> imageManifests = buildResults.ToDictionary(
            pair => pair.Key.ToString(),
            pair => pair.Value.ImageManifest);

        if (!string.IsNullOrWhiteSpace(options.OutputFilePath))
        {
            ImageArtifactDetails imageArtifactDetails = new() { Manifests = imageManifests };
            ImageArtifactDetailsIO.WriteFile(imageArtifactDetails, options.OutputFilePath);
        }

        if (pushTarget is not null)
        {
            await AttachImageInfoReferrersAsync(
                buildSteps,
                buildResults,
                dependencyGraph,
                pushTarget,
                cancellationToken);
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

    private async Task<Dictionary<PlatformKey, BuildImageResult>> BuildImagesAsync(
        string? registry,
        DependencyGraph dependencyGraph,
        IReadOnlyList<BuildStep> buildSteps,
        RegistryTarget? pushTarget,
        BuildxOptions options,
        CancellationToken cancellationToken)
    {
        await using IAsyncDisposable _ = await registryAuthenticator.LoginAsync(registry, cancellationToken);

        Dictionary<PlatformKey, BuildImageResult> results = [];
        foreach (BuildStep buildStep in buildSteps)
        {
            results[buildStep.Key] = pushTarget is not null
                ? await dockerImageBuilder.BuildAndPushAsync(
                    buildStep,
                    pushTarget,
                    stagedParentImages: GetStagedParentImages(buildStep.Key, results, dependencyGraph, pushTarget),
                    noCache: options.NoCache,
                    options.DockerBuildOptions,
                    cancellationToken)
                : new BuildImageResult(
                    await dockerImageBuilder.BuildAsync(
                        buildStep,
                        noCache: options.NoCache,
                        options.DockerBuildOptions,
                        cancellationToken),
                    BaseImages: null);
        }

        return results;
    }

    private static Dictionary<string, string> GetStagedParentImages(
        PlatformKey platformKey,
        Dictionary<PlatformKey, BuildImageResult> pushedResults,
        DependencyGraph dependencyGraph,
        RegistryTarget pushTarget)
    {
        // Map each DependsOn parent's canonical FROM reference to the staging tag@digest it was
        // just pushed to. Linux BuildKit uses this via --build-context so downstream Dockerfiles
        // can keep canonical FROM lines while pulling the freshly pushed parent from staging.
        Dictionary<string, string> stagedParentImages = [];
        foreach (PlatformKey dependencyKey in dependencyGraph.Dependencies[platformKey])
        {
            // Dependencies not built in this run are assumed to already exist at their canonical reference.
            if (!pushedResults.TryGetValue(dependencyKey, out BuildImageResult? parentResult))
            {
                continue;
            }

            PlatformEntry parentEntry = dependencyGraph.Platforms[dependencyKey];
            RepositoryLocation stagedLocation = pushTarget.GetRepositoryLocation(parentEntry.Repo);
            string? pushedDigest = parentResult.ImageManifest.Digest;

            foreach (ImageReference canonicalReference in parentEntry.GetPlatformReferences())
            {
                string canonicalText = canonicalReference.ToString();
                string stagedTag = stagedLocation.WithTag(canonicalReference.Tag);
                if (string.Equals(canonicalText, stagedTag, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Pin by digest so BuildKit resolves the exact manifest we just pushed rather than
                // hitting a stale local cache or tag race.
                stagedParentImages[canonicalText] = !string.IsNullOrWhiteSpace(pushedDigest)
                    ? $"{stagedTag}@{pushedDigest}"
                    : stagedTag;
            }
        }

        return stagedParentImages;
    }

    private async Task AttachImageInfoReferrersAsync(
        IReadOnlyList<BuildStep> buildSteps,
        Dictionary<PlatformKey, BuildImageResult> buildResults,
        DependencyGraph dependencyGraph,
        RegistryTarget pushTarget,
        CancellationToken cancellationToken)
    {
        foreach (BuildStep step in buildSteps)
        {
            BuildImageResult buildResult = buildResults[step.Key];
            if (buildResult.BaseImages is null)
            {
                continue;
            }

            Dictionary<string, string> normalizedBaseImages = RewriteStagingParentReferences(
                step.Key,
                buildResult.BaseImages,
                dependencyGraph,
                pushTarget);

            ImageManifest pushedManifest = buildResult.ImageManifest;
            string digestReference = $"{pushedManifest.Registry}/{pushedManifest.Repository}@{pushedManifest.Digest}";
            await imageInfoMetadataService.AttachBaseImagesAsync(digestReference, normalizedBaseImages, cancellationToken);
        }
    }

    private static Dictionary<string, string> RewriteStagingParentReferences(
        PlatformKey platformKey,
        IReadOnlyDictionary<string, string> capturedBaseImages,
        DependencyGraph dependencyGraph,
        RegistryTarget pushTarget)
    {
        Dictionary<string, string> stagingToCanonical = [];
        foreach (PlatformKey dependencyKey in dependencyGraph.Dependencies[platformKey])
        {
            PlatformEntry parentEntry = dependencyGraph.Platforms[dependencyKey];
            RepositoryLocation stagingLocation = pushTarget.GetRepositoryLocation(parentEntry.Repo);

            foreach (ImageReference canonicalReference in parentEntry.GetPlatformReferences())
            {
                string stagingReference = BuildMetadataParser.NormalizeImageReference(
                    stagingLocation.WithTag(canonicalReference.Tag));
                string canonical = BuildMetadataParser.NormalizeImageReference(
                    (canonicalReference with { Registry = canonicalReference.Registry ?? pushTarget.Registry }).ToString());
                stagingToCanonical[stagingReference] = canonical;
            }
        }

        Dictionary<string, string> normalized = [];
        foreach ((string imageReference, string digest) in capturedBaseImages)
        {
            string key = stagingToCanonical.TryGetValue(imageReference, out string? canonical)
                ? canonical
                : imageReference;
            normalized[key] = digest;
        }

        return normalized;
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
                Repository: platformEntry.Repo.Name,
                Platform: platformEntry.ImagePlatform.Platform,
                DockerfilePath: dockerfileFilePath,
                BuildContextPath: buildContextDirectoryPath,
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

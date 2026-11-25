// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.IO;
using System.Linq;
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

    private static readonly Option<bool> PushOption = new("--push")
    {
        Description = "Push built images to a registry"
    };

    private static readonly Option<string?> RegistryOverrideOption = new("--registry-override")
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

    public Command GetCliCommand()
    {
        Command command = new(
            name: "buildx",
            description: "Experimental build command for V2 manifests (preview)")
        {
            ManifestArgument,
            KeyOption,
            IncludeDependenciesOption,
            PushOption,
            RegistryOverrideOption,
            RepoPrefixOption,
            OutputOption
        };

        command.SetAction((parseResult, cancellationToken) =>
        {
            BuildxOptions options = new(
                ManifestPath: parseResult.GetRequiredValue(ManifestArgument),
                SelectedKeys: parseResult.GetValue(KeyOption) ?? [],
                IncludeDependencies: parseResult.GetValue(IncludeDependenciesOption),
                Push: parseResult.GetValue(PushOption),
                RegistryOverride: parseResult.GetValue(RegistryOverrideOption),
                RepoPrefix: parseResult.GetValue(RepoPrefixOption) ?? string.Empty,
                OutputPath: parseResult.GetValue(OutputOption));

            return ExecuteAsync(options, cancellationToken);
        });

        return command;
    }

    private async Task ExecuteAsync(BuildxOptions options, CancellationToken cancellationToken)
    {
        ManifestFile manifestFile = ManifestSerializer.Load(options.ManifestPath);
        DependencyGraph graph = manifestFile.Manifest.CreateDependencyGraph();

        IEnumerable<PlatformKey> targetKeys = options.SelectedKeys.Length > 0
            ? options.SelectedKeys
            : await GetLocalPlatformKeysAsync(graph, cancellationToken);

        List<PlatformKey> buildOrder = graph.GetBuildOrder(targetKeys, options.IncludeDependencies);
        List<BuildStep> steps = GetBuildSteps(manifestFile, graph, buildOrder);

        Dictionary<string, ImageManifest> manifests;
        if (options.Push)
        {
            string pushRegistry = GetPushRegistry(manifestFile.Manifest, options.RegistryOverride);
            EnsurePlatformsHaveTags(steps);
            await BuildAllAsync(steps, cancellationToken);
            manifests = await PushAllAsync(
                steps,
                pushRegistry: pushRegistry,
                repoPrefix: options.RepoPrefix,
                cancellationToken);
        }
        else
        {
            await BuildAllAsync(steps, cancellationToken);
            manifests = CreateLocalManifests(steps);
        }

        if (!string.IsNullOrWhiteSpace(options.OutputPath))
        {
            await WriteArtifactDetailsAsync(options.OutputPath, manifests, cancellationToken);
        }
    }

    private async Task BuildAllAsync(List<BuildStep> steps, CancellationToken cancellationToken)
    {
        foreach (BuildStep step in steps)
        {
            await dockerImageBuilder.BuildAsync(step, cancellationToken);
        }
    }

    private async Task<Dictionary<string, ImageManifest>> PushAllAsync(
        List<BuildStep> steps,
        string pushRegistry,
        string repoPrefix,
        CancellationToken cancellationToken)
    {
        Dictionary<string, ImageManifest> manifests = [];

        foreach (BuildStep step in steps)
        {
            string pushedRepository = $"{repoPrefix}{step.Repository}";
            List<string> digests = [];

            foreach (ImageReference source in step.Tags)
            {
                ImageReference destination = source with
                {
                    Registry = pushRegistry,
                    Repository = pushedRepository
                };

                string pushedDigest = await dockerImageBuilder.PushAsync(
                    source: source,
                    destination: destination,
                    cancellationToken);

                digests.Add(pushedDigest);
            }

            string[] distinctDigests = digests.Distinct(StringComparer.Ordinal).ToArray();
            if (distinctDigests.Length != 1)
            {
                string digestList = string.Join(", ", distinctDigests);
                throw new InvalidOperationException(
                    $"Expected exactly one pushed digest for platform '{step.Key}', got {distinctDigests.Length}: [{digestList}].");
            }

            string digest = distinctDigests[0];
            string[] tags = step.Tags.Select(tag => tag.Tag).ToArray();
            string manifestKey = step.Key.ToString();

            ImageManifest imageManifest = new()
            {
                Registry = pushRegistry,
                Repository = pushedRepository,
                Digest = digest,
                Tags = tags
            };

            manifests.Add(manifestKey, imageManifest);
        }

        return manifests;
    }

    private static Dictionary<string, ImageManifest> CreateLocalManifests(List<BuildStep> steps) =>
        steps.ToDictionary(
            step => step.Key.ToString(),
            step => new ImageManifest
            {
                Registry = step.Registry,
                Repository = step.Repository,
                Tags = step.Tags.Select(tag => tag.Tag).ToArray()
            });

    private static void EnsurePlatformsHaveTags(List<BuildStep> steps)
    {
        List<string> errors = steps
            .Where(step => step.Tags.Count == 0)
            .Select(step =>
                $"Platform '{step.Key}' has no tags; pushing manifests by digest without a tag is not supported by the Docker CLI.")
            .ToList();

        if (errors.Count > 0)
        {
            string errorList = string.Join(Environment.NewLine, errors);
            throw new InvalidOperationException($"""
                Cannot push built images:
                {errorList}
                """);
        }
    }

    private static async Task WriteArtifactDetailsAsync(
        string outputPath,
        Dictionary<string, ImageManifest> manifests,
        CancellationToken cancellationToken)
    {
        string fullOutputPath = Path.GetFullPath(outputPath);
        string? outputDirectory = Path.GetDirectoryName(fullOutputPath);
        if (outputDirectory is not null)
        {
            Directory.CreateDirectory(outputDirectory);
        }

        ImageArtifactDetails details = new()
        {
            Manifests = manifests
        };

        string json = ImageArtifactDetailsSerializer.Serialize(details);
        await File.WriteAllTextAsync(path: fullOutputPath, contents: json, cancellationToken);
    }

    private static string GetPushRegistry(Manifest manifest, string? registryOverride)
    {
        string? registry = string.IsNullOrWhiteSpace(registryOverride)
            ? manifest.Registry
            : registryOverride;

        if (string.IsNullOrWhiteSpace(registry))
        {
            throw new InvalidOperationException(
                "Cannot push images because neither --registry-override nor the manifest registry is set.");
        }

        return registry.TrimEnd('/');
    }

    private async Task<List<PlatformKey>> GetLocalPlatformKeysAsync(
        DependencyGraph graph,
        CancellationToken cancellationToken)
    {
        // localPlatform is "<os>/<arch>" without a variant, e.g. "linux/amd64", "linux/arm64", or "windows/amd64".
        // Manifest platforms may include a variant. When localPlatform is "linux/arm64":
        //   "linux/arm64" -> match, "linux/arm64/v8" -> match, "linux/arm/v7" -> no, "linux/amd64" -> no.
        string localPlatform = await dockerImageBuilder.GetPlatformAsync(cancellationToken);
        string variantPrefix = $"{localPlatform}/";

        List<PlatformKey> matchingKeys = graph.Platforms
            .Where(pair =>
                pair.Value.ImagePlatform.Platform.Equals(localPlatform, StringComparison.Ordinal)
                || pair.Value.ImagePlatform.Platform.StartsWith(variantPrefix, StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .ToList();

        if (matchingKeys.Count == 0)
        {
            throw new InvalidOperationException(
                $"No platforms in the manifest match the local Docker platform '{localPlatform}'. Specify --key to select platforms explicitly.");
        }

        return matchingKeys;
    }

    private static List<BuildStep> GetBuildSteps(
        ManifestFile manifestFile,
        DependencyGraph graph,
        List<PlatformKey> buildOrder)
    {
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
                Registry: platform.Registry,
                Repository: platform.Repo.Name,
                Platform: platform.ImagePlatform.Platform,
                DockerfilePath: dockerfilePath,
                BuildContextPath: buildContextPath,
                Tags: tags);

            steps.Add(step);
        }

        if (errors.Count > 0)
        {
            string errorList = string.Join(Environment.NewLine, errors);
            throw new InvalidOperationException($"""
                Failed to create build plan:
                {errorList}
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

    private sealed record BuildxOptions(
        string ManifestPath,
        PlatformKey[] SelectedKeys,
        bool IncludeDependencies,
        bool Push,
        string? RegistryOverride,
        string RepoPrefix,
        string? OutputPath);
}

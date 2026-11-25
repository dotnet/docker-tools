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
        Description = "Path to write the V2 image artifact details JSON file (requires --push)"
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

        command.Validators.Add(result =>
        {
            string? outputPath = result.GetValue(OutputOption);
            bool push = result.GetValue(PushOption);
            if (!string.IsNullOrWhiteSpace(outputPath) && !push)
            {
                result.AddError("--output requires --push.");
            }
        });

        command.SetAction((parseResult, cancellationToken) =>
        {
            string manifestPath = parseResult.GetRequiredValue(ManifestArgument);
            PlatformKey[] selectedKeys = parseResult.GetValue(KeyOption) ?? [];
            bool includeDependencies = parseResult.GetValue(IncludeDependenciesOption);
            bool push = parseResult.GetValue(PushOption);
            string? registryOverride = parseResult.GetValue(RegistryOverrideOption);
            string? repoPrefix = parseResult.GetValue(RepoPrefixOption);
            string? outputPath = parseResult.GetValue(OutputOption);

            return ExecuteAsync(
                manifestPath: manifestPath,
                selectedKeys: selectedKeys,
                includeDependencies: includeDependencies,
                push: push,
                registryOverride: registryOverride,
                repoPrefix: repoPrefix,
                outputPath: outputPath,
                cancellationToken: cancellationToken);
        });

        return command;
    }

    private async Task ExecuteAsync(
        string manifestPath,
        PlatformKey[] selectedKeys,
        bool includeDependencies,
        bool push,
        string? registryOverride,
        string? repoPrefix,
        string? outputPath,
        CancellationToken cancellationToken)
    {
        ManifestFile manifestFile = ManifestSerializer.Load(manifestPath);
        string? pushRegistry = GetPushRegistry(manifestFile.Manifest, push, registryOverride);
        string effectiveRepoPrefix = repoPrefix ?? string.Empty;
        string? artifactDetailsPath = string.IsNullOrWhiteSpace(outputPath)
            ? null
            : outputPath;

        DependencyGraph graph = manifestFile.Manifest.CreateDependencyGraph();

        IEnumerable<PlatformKey> targetKeys = selectedKeys.Length > 0
            ? selectedKeys
            : await GetLocalPlatformKeysAsync(graph, cancellationToken);

        List<BuildStep> steps = GetBuildSteps(
            manifestFile,
            graph,
            targetKeys,
            includeDependencies: includeDependencies,
            push: push);

        Dictionary<string, ImageManifest> manifests = [];

        foreach (BuildStep step in steps)
        {
            await dockerImageBuilder.BuildAsync(step, cancellationToken);

            if (pushRegistry is not null)
            {
                string pushedRepository = $"{effectiveRepoPrefix}{step.Tags[0].Repository}";

                foreach (ImageReference source in step.Tags)
                {
                    ImageReference destination = source with
                    {
                        Registry = pushRegistry,
                        Repository = pushedRepository
                    };

                    await dockerImageBuilder.PushAsync(
                        source: source,
                        destination: destination,
                        cancellationToken);
                }

                if (artifactDetailsPath is not null)
                {
                    ImageReference pushedReference = step.Tags[0] with
                    {
                        Registry = pushRegistry,
                        Repository = pushedRepository
                    };

                    string digest = await dockerImageBuilder.GetDigestAsync(pushedReference, cancellationToken);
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
            }
        }

        if (artifactDetailsPath is not null)
        {
            await WriteArtifactDetailsAsync(artifactDetailsPath, manifests, cancellationToken);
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

    private static string? GetPushRegistry(Manifest manifest, bool push, string? registryOverride)
    {
        if (!push)
        {
            return null;
        }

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
        IEnumerable<PlatformKey> platformKeys,
        bool includeDependencies,
        bool push)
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
            if (push && tags.Length == 0)
            {
                errors.Add($"Platform '{key}' has no tags to push.");
                continue;
            }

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

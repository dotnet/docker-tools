// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.DotNet.DockerTools.Common;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public class BuildxCommand(
    DockerImageBuilder dockerImageBuilder,
    IRegistryCredentialsProvider credentialsProvider,
    ILogger<BuildxCommand> logger) : ICommand
{
    public Command GetCliCommand()
    {
        Command command = new(name: "buildx", description: "Experimental build command for V2 manifests (preview)");

        command.AddOptions(BuildxOptions.GetCliArguments(), BuildxOptions.GetCliOptions());
        command.SetAction((parseResult, ct) => ExecuteAsync(BuildxOptions.Parse(parseResult), ct));

        return command;
    }

    private async Task<int> ExecuteAsync(BuildxOptions options, CancellationToken cancellationToken)
    {
        Result<Dictionary<string, ImageManifest>, BuildxError> result =
            await LoadManifest(options.ManifestPath)
                .BindAsync(manifest =>
                    SelectPlatformsAsync(manifest.Graph, options, cancellationToken)
                    .Bind(platforms => CreateBuildSteps(manifest.ManifestFile, platforms, options.BuildArgs))
                    .BindAsync(steps => options.Push
                        ? CreatePushTarget(manifest.ManifestFile.Manifest, options, steps)
                            .BindAsync(target =>
                                BuildWithCredentialsAsync(manifest.ManifestFile.Manifest, steps, options, cancellationToken)
                                .BindAsync(_ => PushWithCredentialsAsync(steps, target, cancellationToken)))
                        : BuildWithCredentialsAsync(manifest.ManifestFile.Manifest, steps, options, cancellationToken))
                    .BindAsyncIf(
                        !string.IsNullOrWhiteSpace(options.OutputPath),
                        manifests => WriteArtifactsAsync(manifests, options.OutputPath!, cancellationToken)));

        return result switch
        {
            Dictionary<string, ImageManifest> => 0,
            BuildxError error => ReportError(error),
        };
    }

    private static Result<ManifestGraph, BuildxError> LoadManifest(string manifestPath)
    {
        try
        {
            ManifestFile manifestFile = ManifestSerializer.Load(manifestPath);
            DependencyGraph graph = manifestFile.Manifest.CreateDependencyGraph();
            return new ManifestGraph(manifestFile, graph);
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or JsonException
            or InvalidDataException)
        {
            return (BuildxError)new ManifestLoadFailure(manifestPath, exception.Message);
        }
    }

    private async Task<Result<IReadOnlyList<PlatformEntry>, BuildxError>> SelectPlatformsAsync(
        DependencyGraph graph,
        BuildxOptions options,
        CancellationToken cancellationToken)
    {
        Result<IReadOnlyList<PlatformKey>, BuildxError> targetKeysResult = options.SelectedKeys switch
        {
            [] => await GetLocalPlatformKeysAsync(graph, cancellationToken),
            _ => ValidateSelectedKeys(graph, options.SelectedKeys),
        };

        return targetKeysResult.Map<IReadOnlyList<PlatformEntry>>(
            targetKeys => graph.GetBuildOrder(targetKeys, options.IncludeDependencies)
                .Select(key => graph.Platforms[key])
                .ToList());
    }

    private static Result<IReadOnlyList<PlatformKey>, BuildxError> ValidateSelectedKeys(
        DependencyGraph graph,
        PlatformKey[] selectedKeys)
    {
        List<PlatformKey> unknownKeys = selectedKeys
            .Where(key => !graph.Platforms.ContainsKey(key))
            .Distinct()
            .ToList();

        return unknownKeys switch
        {
            [] => selectedKeys,
            _ => (BuildxError)new UnknownPlatformKeys(unknownKeys),
        };
    }

    private static Result<PushTarget, BuildxError> CreatePushTarget(
        Manifest manifest,
        BuildxOptions options,
        IReadOnlyList<BuildStep> steps) =>
            GetPushRegistry(manifest, options.RegistryOverride)
                .Bind(registry => EnsurePlatformsHaveTags(steps)
                    .Map(_ => new PushTarget(registry, options.RepoPrefix)));

    private Task<Result<Dictionary<string, ImageManifest>, BuildxError>> BuildWithCredentialsAsync(
        Manifest manifest,
        IReadOnlyList<BuildStep> steps,
        BuildxOptions options,
        CancellationToken cancellationToken) =>
            RegistrySession.LoginAsync(
                GetTargetRegistry(manifest, options.RegistryOverride),
                credentialsProvider,
                dockerImageBuilder,
                logger,
                cancellationToken)
            .MapError(error => (BuildxError)error)
            .UsingAsync(_ => BuildImagesAsync(steps, options, cancellationToken));

    private Task<Result<Dictionary<string, ImageManifest>, BuildxError>> PushWithCredentialsAsync(
        IReadOnlyList<BuildStep> steps,
        PushTarget pushTarget,
        CancellationToken cancellationToken) =>
            // Log in again before pushing to refresh any token that may have expired during a long build.
            RegistrySession.LoginAsync(
                pushTarget.Registry,
                credentialsProvider,
                dockerImageBuilder,
                logger,
                cancellationToken)
            .MapError(error => (BuildxError)error)
            .UsingAsync(_ => PushImagesAsync(steps, pushTarget, cancellationToken));

    private static string? GetTargetRegistry(Manifest manifest, string? registryOverride)
    {
        string? registry = string.IsNullOrWhiteSpace(registryOverride)
            ? manifest.Registry
            : registryOverride;

        return string.IsNullOrWhiteSpace(registry) ? null : registry.TrimEnd('/');
    }

    private Task<Result<Dictionary<string, ImageManifest>, BuildxError>> BuildImagesAsync(
        IReadOnlyList<BuildStep> steps,
        BuildxOptions options,
        CancellationToken cancellationToken) =>
        steps
            .TraverseAsync(step => dockerImageBuilder
                .BuildAsync(step, options.NoCache, options.DockerBuildOptions, cancellationToken)
                .Map(manifest => KeyValuePair.Create(step.Key.ToString(), manifest)))
            .Map(pairs => pairs.ToDictionary())
            .MapError(error => (BuildxError)error);

    private Task<Result<Dictionary<string, ImageManifest>, BuildxError>> PushImagesAsync(
        IReadOnlyList<BuildStep> steps,
        PushTarget pushTarget,
        CancellationToken cancellationToken) =>
        steps
            .TraverseAsync(step => dockerImageBuilder
                .PushAsync(step, pushTarget.Registry, pushTarget.RepoPrefix, cancellationToken)
                .Map(manifest => KeyValuePair.Create(step.Key.ToString(), manifest)))
            .Map(pairs => pairs.ToDictionary())
            .MapError(error => (BuildxError)error);

    private static Result<Unit, BuildxError> EnsurePlatformsHaveTags(IReadOnlyList<BuildStep> steps)
    {
        List<PlatformKey> untaggedKeys = steps
            .Where(step => step.Tags.Count == 0)
            .Select(step => step.Key)
            .ToList();

        return untaggedKeys.Count switch
        {
            0 => Unit.Value,
            _ => (BuildxError)new UntaggedPlatforms(untaggedKeys)
        };
    }

    private static async Task<Result<Dictionary<string, ImageManifest>, BuildxError>> WriteArtifactsAsync(
        Dictionary<string, ImageManifest> manifests,
        string outputPath,
        CancellationToken cancellationToken)
    {
        try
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
            return manifests;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (BuildxError)new OutputWriteFailure(outputPath, ex.Message);
        }
    }

    private static Result<string, BuildxError> GetPushRegistry(Manifest manifest, string? registryOverride) =>
        GetTargetRegistry(manifest, registryOverride) is { } registry
            ? registry
            : (BuildxError)new MissingPushRegistry();

    private async Task<Result<IReadOnlyList<PlatformKey>, BuildxError>> GetLocalPlatformKeysAsync(
        DependencyGraph graph,
        CancellationToken cancellationToken)
    {
        // localPlatform is "<os>/<arch>" without a variant, e.g. "linux/amd64", "linux/arm64", or "windows/amd64".
        // Manifest platforms may include a variant. When localPlatform is "linux/arm64":
        //   "linux/arm64" -> match, "linux/arm64/v8" -> match, "linux/arm/v7" -> no, "linux/amd64" -> no.
        Result<string, BuildxError> platformResult = await dockerImageBuilder
            .GetPlatformAsync(cancellationToken)
            .MapError(error => (BuildxError)error);

        return platformResult.Bind<IReadOnlyList<PlatformKey>>(localPlatform =>
        {
            string variantPrefix = $"{localPlatform}/";

            List<PlatformKey> matchingKeys = graph.Platforms
                .Where(pair =>
                    pair.Value.ImagePlatform.Platform.Equals(localPlatform, StringComparison.Ordinal)
                    || pair.Value.ImagePlatform.Platform.StartsWith(variantPrefix, StringComparison.Ordinal))
                .Select(pair => pair.Key)
                .ToList();

            return matchingKeys.Count > 0
                ? matchingKeys
                : (BuildxError)new NoMatchingLocalPlatform(localPlatform);
        });
    }

    private static Result<IReadOnlyList<BuildStep>, BuildxError> CreateBuildSteps(
        ManifestFile manifestFile,
        IReadOnlyList<PlatformEntry> platforms,
        IReadOnlyDictionary<string, string> cliBuildArgs)
    {
        List<BuildStep> steps = [];
        List<MissingDockerfile> missing = [];

        foreach (PlatformEntry platform in platforms)
        {
            string dockerfilePath = manifestFile.GetDockerfilePath(platform.ImagePlatform);
            string? buildContextPath = Path.GetDirectoryName(dockerfilePath);

            if (!File.Exists(dockerfilePath) || buildContextPath is null)
            {
                missing.Add(new MissingDockerfile(platform.Key, dockerfilePath));
                continue;
            }

            ImageReference[] tags = [.. platform.GetPlatformReferences()];
            Dictionary<string, string> buildArgs = GetBuildArgs(cliBuildArgs, platform.ImagePlatform.BuildArgs);
            BuildStep step = new(
                Key: platform.Key,
                Repository: platform.Repo.Name,
                Platform: platform.ImagePlatform.Platform,
                DockerfilePath: dockerfilePath,
                BuildContextPath: buildContextPath,
                Tags: tags,
                BuildArgs: buildArgs);

            steps.Add(step);
        }

        return missing.Count > 0
            ? (BuildxError)new MissingDockerfiles(missing)
            : steps;
    }

    private static Dictionary<string, string> GetBuildArgs(
        IReadOnlyDictionary<string, string> cliBuildArgs,
        IReadOnlyDictionary<string, string> platformBuildArgs)
    {
        Dictionary<string, string> buildArgs = [];

        foreach ((string key, string value) in platformBuildArgs)
        {
            buildArgs[key] = value;
        }

        foreach ((string key, string value) in cliBuildArgs)
        {
            buildArgs[key] = value;
        }

        return buildArgs;
    }

    private int ReportError(BuildxError error)
    {
        string message = FormatError(error);
        logger.LogError("{Error}", message);
        return 1;
    }

    internal static string FormatError(BuildxError error) => error switch
    {
        ManifestLoadFailure e => $"Failed to load manifest '{e.Path}': {e.Reason}",

        UnknownPlatformKeys e => $"""
            Unknown platform key(s):
            {string.Join(Environment.NewLine, e.Keys.Select(key => $"Platform '{key}' is not in the manifest."))}
            """,

        NoMatchingLocalPlatform e =>
            $"No platforms in the manifest match the local Docker platform '{e.LocalPlatform}'."
                + $" Specify {BuildxOptions.KeyOption.Name} to select platforms explicitly.",

        MissingDockerfiles e => $"""
            Missing Dockerfile(s):
            {string.Join(
                Environment.NewLine,
                e.Missing.Select(m => $"Dockerfile for platform '{m.Key}' was not found: '{m.Path}'."))}
            """,

        MissingPushRegistry =>
            $"Cannot push images because neither {BuildxOptions.RegistryOverrideOption.Name} nor the manifest registry is set.",

        UntaggedPlatforms e => $"""
            Cannot push images:
            {string.Join(Environment.NewLine, e.Keys.Select(key =>
                $"Platform '{key}' has no tags. Pushing manifests by digest without a tag is not supported by the Docker CLI."))}
            """,

        RegistryLoginError e => FormatError(e),
        DockerCommandError e => FormatError(e),
        GetPlatformError e => FormatError(e),
        PushError e => FormatError(e),
        OutputWriteFailure e => $"Failed to write artifact details to '{e.Path}': {e.Reason}",
    };

    private static string FormatError(RegistryLoginError error) => error switch
    {
        RegistryAuthFailure e => $"Failed to authenticate with registry '{e.Registry}': {e.Reason}",
        DockerCommandError e => FormatError(e),
    };

    private static string FormatError(GetPlatformError error) => error switch
    {
        DockerCommandError e => FormatError(e),
        DockerPlatformUnavailable => "Failed to determine local Docker platform.",
    };

    private static string FormatError(PushError error) => error switch
    {
        PushTagError e => FormatError(e),
        DigestMismatch e =>
            $"Expected exactly one pushed digest for platform '{e.Key}', got {e.Digests.Count}:"
                + $" [{string.Join(", ", e.Digests)}].",
    };

    private static string FormatError(PushTagError error) => error switch
    {
        DockerCommandError e => FormatError(e),
        DigestLookupFailure e => $"Failed to resolve pushed digest for '{e.Reference}': {e.Reason}",
    };

    internal static string FormatError(DockerCommandError error) => error switch
    {
        ProcessFailedToStart { Reason: { Length: > 0 } reason } e =>
            $"Failed to start '{e.FileName} {e.Arguments}': {reason}",

        ProcessFailedToStart e =>
            $"Failed to start '{e.FileName} {e.Arguments}'.",

        DockerCommandFailure e =>
            $"Command 'docker {e.Arguments}' exited with exit code {e.Output.ExitStatus.ExitCode}.",
    };

    private sealed record ManifestGraph(ManifestFile ManifestFile, DependencyGraph Graph);

    private sealed record PushTarget(string Registry, string RepoPrefix);
}

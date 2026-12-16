// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.DotNet.DockerTools.Common;
using Microsoft.DotNet.ImageBuilder.Configuration;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;
using Microsoft.DotNet.ImageBuilder.Oras;
using Microsoft.Extensions.Options;
using OrasProject.Oras.Exceptions;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed class DockerImageBuilder(
    IProcessRunner processRunner,
    DockerCli dockerCli,
    IOrasService orasService,
    ICopyImageService copyImageService,
    ImageInfoMetadataService imageInfoMetadataService,
    IOptions<PublishConfiguration> publishConfigOptions,
    ILogger<DockerImageBuilder> logger)
{
    private sealed record BuildStep(
        PlatformKey Key,
        Repo Repo,
        string Platform,
        string DockerfileFilePath,
        string BuildContextDirectoryPath,
        IReadOnlyList<ImageReference> ImageReferences,
        IReadOnlyDictionary<string, string> ManifestBuildArgs,
        IReadOnlyDictionary<string, string> CliBuildArgOverrides,
        IReadOnlyDictionary<string, string> EffectiveBuildArgs,
        bool NoCache,
        IReadOnlyList<string> DockerBuildOptions);

    // On containerd image stores (such as Docker Desktop), BuildKit attaches an OCI provenance attestation
    // manifest by default, which wraps single-platform builds in an OCI image index.
    private static readonly Dictionary<string, string> BuildEnvironment = new()
    {
        ["BUILDKIT_PROGRESS"] = "plain",
        ["BUILDX_NO_DEFAULT_ATTESTATIONS"] = "1"
    };

    public async Task<Dictionary<PlatformKey, ImageManifest>> BuildAsync(
        ManifestFile manifestFile,
        DependencyGraph dependencyGraph,
        IReadOnlyList<PlatformKey> orderedPlatformKeys,
        IReadOnlyDictionary<string, string> buildArgOverrides,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        RegistryTarget? registryTarget,
        bool push,
        CancellationToken cancellationToken)
    {
        List<BuildStep> buildSteps = CreateBuildSteps(
            manifestFile,
            dependencyGraph,
            orderedPlatformKeys,
            buildArgOverrides,
            noCache,
            dockerBuildOptions);

        string buildPlatform = await dockerCli.GetPlatformAsync(cancellationToken);

        if (!push)
        {
            return await BuildLocalImagesAsync(buildSteps, registryTarget, buildPlatform, cancellationToken);
        }

        ArgumentNullException.ThrowIfNull(registryTarget);
        EnsureAllPlatformsHaveTags(buildSteps);
        return await BuildAndPushImagesAsync(dependencyGraph, buildSteps, registryTarget, buildPlatform, cancellationToken);
    }

    private async Task<Dictionary<PlatformKey, ImageManifest>> BuildLocalImagesAsync(
        IReadOnlyList<BuildStep> buildSteps,
        RegistryTarget? registryTarget,
        string buildPlatform,
        CancellationToken cancellationToken)
    {
        Dictionary<PlatformKey, ImageManifest> builtManifests = [];
        Dictionary<string, IAsyncDisposable> activeLogins = [with(StringComparer.OrdinalIgnoreCase)];

        try
        {
            foreach (BuildStep buildStep in buildSteps)
            {
                IReadOnlyList<DockerfileBaseImage> baseImages = ParseDockerfileBaseImages(buildStep, buildPlatform);
                foreach (DockerfileBaseImage baseImage in baseImages)
                {
                    ImageName parsedBaseImage = ImageName.ParseNormalized(baseImage.BuildReference);
                    await EnsureLoggedInAsync(activeLogins, parsedBaseImage.Registry, cancellationToken);
                }

                string[] tags = GetTargetTags(buildStep, registryTarget);
                await RunDockerBuildAsync(buildStep, tags, cancellationToken);

                string repository = registryTarget is not null
                    ? registryTarget.GetRepositoryLocation(buildStep.Repo).Repository
                    : buildStep.Repo.Name;

                builtManifests[buildStep.Key] = new ImageManifest
                {
                    Registry = registryTarget?.Registry,
                    Repository = repository,
                    Tags = buildStep.ImageReferences.Select(reference => reference.Tag).ToArray()
                };
            }
        }
        finally
        {
            await DisposeLoginsAsync(activeLogins);
        }

        return builtManifests;
    }

    private async Task<Dictionary<PlatformKey, ImageManifest>> BuildAndPushImagesAsync(
        DependencyGraph dependencyGraph,
        IReadOnlyList<BuildStep> buildSteps,
        RegistryTarget pushTarget,
        string buildPlatform,
        CancellationToken cancellationToken)
    {
        Dictionary<PlatformKey, ImageManifest> builtManifests = [];
        Dictionary<string, string> resolvedDigests = [with(StringComparer.Ordinal)];
        HashSet<string> builtReferences = [with(StringComparer.Ordinal)];
        Dictionary<string, string> pulledPlatforms = [with(StringComparer.Ordinal)];
        Dictionary<string, IAsyncDisposable> activeLogins = [with(StringComparer.OrdinalIgnoreCase)];

        try
        {
            await EnsureLoggedInAsync(activeLogins, pushTarget.Registry, cancellationToken);

            foreach (BuildStep buildStep in buildSteps)
            {
                IReadOnlyList<BaseImage> baseImages = await PullAndRecordBaseImagesAsync(
                    dependencyGraph: dependencyGraph,
                    step: buildStep,
                    buildPlatform: buildPlatform,
                    resolvedDigests: resolvedDigests,
                    builtReferences: builtReferences,
                    pulledPlatforms: pulledPlatforms,
                    activeLogins: activeLogins,
                    cancellationToken: cancellationToken);

                RepositoryLocation targetLocation = pushTarget.GetRepositoryLocation(buildStep.Repo);
                string[] targetTags = GetTargetTags(buildStep, pushTarget);

                await RunDockerBuildAsync(buildStep, targetTags, cancellationToken);

                foreach (string targetTag in targetTags)
                {
                    await RunDockerCheckedAsync(
                        arguments: ["push", targetTag],
                        environment: null,
                        logLevel: LogLevel.Information,
                        cancellationToken: cancellationToken);
                }

                string representativeTag = targetTags[0];
                Descriptor descriptor = await orasService.GetDescriptorAsync(representativeTag, cancellationToken);

                foreach (string targetTag in targetTags)
                {
                    string normalizedTargetTag = ImageName.Normalize(targetTag);
                    builtReferences.Add(normalizedTargetTag);
                    resolvedDigests[normalizedTargetTag] = descriptor.Digest;
                }

                await imageInfoMetadataService.AttachAsync(
                    digestReference: targetLocation.WithDigest(descriptor.Digest),
                    imageInfo: new ImageInfo(baseImages),
                    cancellationToken: cancellationToken);

                builtManifests[buildStep.Key] = CreatePushedManifest(buildStep, targetLocation, descriptor.Digest);
            }
        }
        finally
        {
            await DisposeLoginsAsync(activeLogins);
        }

        return builtManifests;
    }

    private async Task<IReadOnlyList<BaseImage>> PullAndRecordBaseImagesAsync(
        DependencyGraph dependencyGraph,
        BuildStep step,
        string buildPlatform,
        Dictionary<string, string> resolvedDigests,
        HashSet<string> builtReferences,
        Dictionary<string, string> pulledPlatforms,
        Dictionary<string, IAsyncDisposable> activeLogins,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<DockerfileBaseImage> dockerfileBaseImages = ParseDockerfileBaseImages(step, buildPlatform);
        HashSet<string> canonicalDependencyReferences = GetCanonicalDependencyReferences(dependencyGraph, step.Key);
        Dictionary<string, string> baseDigestsByCanonicalReference = [with(StringComparer.Ordinal)];

        foreach (DockerfileBaseImage dockerfileBaseImage in dockerfileBaseImages)
        {
            string digest;
            if (builtReferences.Contains(dockerfileBaseImage.BuildReference))
            {
                digest = resolvedDigests[dockerfileBaseImage.BuildReference];
            }
            else
            {
                ImageName parsedBuildReference = ImageName.ParseNormalized(dockerfileBaseImage.BuildReference);

                if (!resolvedDigests.TryGetValue(dockerfileBaseImage.BuildReference, out string? cachedDigest))
                {
                    bool isDependsOnParent = canonicalDependencyReferences.Contains(dockerfileBaseImage.CanonicalReference);
                    cachedDigest = await EnsureBaseImageAvailableAndGetDigestAsync(
                        dockerfileBaseImage: dockerfileBaseImage,
                        parsedBuildReference: parsedBuildReference,
                        isDependsOnParent: isDependsOnParent,
                        cancellationToken: cancellationToken);

                    resolvedDigests[dockerfileBaseImage.BuildReference] = cachedDigest;
                }

                digest = cachedDigest;

                bool needsPull = !pulledPlatforms.TryGetValue(
                    dockerfileBaseImage.BuildReference,
                    out string? lastPulledPlatform)
                    || !string.Equals(lastPulledPlatform, dockerfileBaseImage.Platform, StringComparison.OrdinalIgnoreCase);

                if (needsPull)
                {
                    await EnsureLoggedInAsync(activeLogins, parsedBuildReference.Registry, cancellationToken);

                    string pullReference = $"{parsedBuildReference.Registry}/{parsedBuildReference.Repo}@{digest}";
                    await RunDockerCheckedAsync(
                        arguments: ["pull", "--platform", dockerfileBaseImage.Platform, pullReference],
                        environment: null,
                        logLevel: LogLevel.Information,
                        cancellationToken: cancellationToken);

                    if (string.IsNullOrEmpty(parsedBuildReference.Digest))
                    {
                        await RunDockerCheckedAsync(
                            arguments: ["tag", pullReference, dockerfileBaseImage.BuildReference],
                            environment: null,
                            logLevel: LogLevel.Information,
                            cancellationToken: cancellationToken);
                    }

                    pulledPlatforms[dockerfileBaseImage.BuildReference] = dockerfileBaseImage.Platform;
                }
            }

            baseDigestsByCanonicalReference[dockerfileBaseImage.CanonicalReference] = digest;
        }

        return baseDigestsByCanonicalReference
            .Select(pair => new BaseImage(Reference: pair.Key, Digest: pair.Value))
            .ToArray();
    }

    private async Task<string> EnsureBaseImageAvailableAndGetDigestAsync(
        DockerfileBaseImage dockerfileBaseImage,
        ImageName parsedBuildReference,
        bool isDependsOnParent,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(parsedBuildReference.Digest))
        {
            return parsedBuildReference.Digest;
        }

        bool isRedirected = !string.Equals(
            dockerfileBaseImage.CanonicalReference,
            dockerfileBaseImage.BuildReference,
            StringComparison.Ordinal);

        if (isRedirected && CanImportIntoRegistry(parsedBuildReference))
        {
            string? targetDigest = await TryGetDigestAsync(dockerfileBaseImage.BuildReference, cancellationToken);
            if (isDependsOnParent)
            {
                if (targetDigest is not null)
                {
                    return targetDigest;
                }

                await ImportBaseImageAsync(
                    sourceReference: dockerfileBaseImage.CanonicalReference,
                    destinationImage: parsedBuildReference,
                    copyReferrers: true,
                    cancellationToken: cancellationToken);
            }
            else
            {
                string? canonicalDigest = await TryGetDigestAsync(dockerfileBaseImage.CanonicalReference, cancellationToken);
                if (targetDigest is null
                    || (canonicalDigest is not null
                        && !string.Equals(targetDigest, canonicalDigest, StringComparison.OrdinalIgnoreCase)))
                {
                    await ImportBaseImageAsync(
                        sourceReference: dockerfileBaseImage.CanonicalReference,
                        destinationImage: parsedBuildReference,
                        copyReferrers: false,
                        cancellationToken: cancellationToken);
                }
                else
                {
                    return targetDigest;
                }
            }
        }

        Descriptor descriptor = await orasService.GetDescriptorAsync(
            dockerfileBaseImage.BuildReference,
            cancellationToken);
        return descriptor.Digest;
    }

    private bool CanImportIntoRegistry(ImageName destinationImage) =>
        !string.IsNullOrEmpty(destinationImage.Registry)
        && !string.IsNullOrEmpty(destinationImage.Tag)
        && string.IsNullOrEmpty(destinationImage.Digest)
        && publishConfigOptions.Value.FindRegistryAuthentication(destinationImage.Registry) is not null;

    private async Task ImportBaseImageAsync(
        string sourceReference,
        ImageName destinationImage,
        bool copyReferrers,
        CancellationToken cancellationToken)
    {
        ImageName parsedSource = ImageName.ParseNormalized(sourceReference);
        string srcTagName = !string.IsNullOrEmpty(parsedSource.Digest)
            ? $"{parsedSource.Repo}@{parsedSource.Digest}"
            : $"{parsedSource.Repo}:{parsedSource.Tag}";
        string destTagName = $"{destinationImage.Repo}:{destinationImage.Tag}";

        logger.LogInformation(
            "Importing base image '{SourceReference}' -> '{DestinationReference}'",
            sourceReference,
            destinationImage.ToString());

        await copyImageService.ImportImageAsync(
            destTagNames: [destTagName],
            destAcrName: destinationImage.Registry,
            srcTagName: srcTagName,
            copyReferrers: copyReferrers,
            cancellationToken: cancellationToken,
            srcRegistryName: parsedSource.Registry);
    }

    private async Task<string?> TryGetDigestAsync(string imageReference, CancellationToken cancellationToken)
    {
        try
        {
            Descriptor descriptor = await orasService.GetDescriptorAsync(imageReference, cancellationToken);
            return descriptor.Digest;
        }
        catch (Exception ex) when (ex is NotFoundException or HttpRequestException { StatusCode: HttpStatusCode.NotFound })
        {
            return null;
        }
    }

    private static HashSet<string> GetCanonicalDependencyReferences(
        DependencyGraph dependencyGraph,
        PlatformKey platformKey)
    {
        HashSet<string> references = [with(StringComparer.Ordinal)];
        foreach (PlatformKey dependencyKey in dependencyGraph.Dependencies[platformKey])
        {
            PlatformEntry parentEntry = dependencyGraph.Platforms[dependencyKey];
            foreach (ImageReference parentReference in parentEntry.GetPlatformReferences())
            {
                references.Add(ImageName.Normalize(parentReference.ToString()));
            }
        }

        return references;
    }

    private static IReadOnlyList<DockerfileBaseImage> ParseDockerfileBaseImages(BuildStep step, string buildPlatform)
    {
        string dockerfileContent = File.ReadAllText(step.DockerfileFilePath);
        try
        {
            return DockerfileBaseImageParser.Parse(
                dockerfileContent: dockerfileContent,
                targetPlatform: step.Platform,
                manifestBuildArgs: step.ManifestBuildArgs,
                cliBuildArgOverrides: step.CliBuildArgOverrides,
                buildPlatform: buildPlatform);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException(
                $"Failed to analyze Dockerfile '{step.DockerfileFilePath}' for platform '{step.Key}': {ex.Message}",
                ex);
        }
    }

    private Task RunDockerBuildAsync(
        BuildStep step,
        IReadOnlyList<string> tags,
        CancellationToken cancellationToken)
    {
        List<string> arguments = CreateBuildArguments(step, tags);
        return RunDockerCheckedAsync(
            arguments: [.. arguments],
            environment: BuildEnvironment,
            logLevel: LogLevel.Information,
            cancellationToken: cancellationToken);
    }

    private async Task EnsureLoggedInAsync(
        Dictionary<string, IAsyncDisposable> activeLogins,
        string registry,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(registry) || activeLogins.ContainsKey(registry))
        {
            return;
        }

        activeLogins[registry] = await dockerCli.LoginAsync(registry, cancellationToken);
    }

    private static async Task DisposeLoginsAsync(Dictionary<string, IAsyncDisposable> activeLogins)
    {
        foreach (IAsyncDisposable lease in activeLogins.Values)
        {
            await lease.DisposeAsync();
        }
    }

    private static string[] GetTargetTags(BuildStep step, RegistryTarget? registryTarget)
    {
        if (registryTarget is null)
        {
            return step.ImageReferences.Select(reference => reference.ToString()).ToArray();
        }

        RepositoryLocation targetLocation = registryTarget.GetRepositoryLocation(step.Repo);
        return step.ImageReferences
            .Select(reference => targetLocation.WithTag(reference.Tag))
            .ToArray();
    }

    private static List<BuildStep> CreateBuildSteps(
        ManifestFile manifestFile,
        DependencyGraph dependencyGraph,
        IReadOnlyList<PlatformKey> orderedPlatformKeys,
        IReadOnlyDictionary<string, string> buildArgOverrides,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions)
    {
        List<BuildStep> buildSteps = [];
        List<string> missingDockerfilePaths = [];

        foreach (PlatformKey platformKey in orderedPlatformKeys)
        {
            PlatformEntry platformEntry = dependencyGraph.Platforms[platformKey];
            string dockerfileFilePath = manifestFile.GetDockerfilePath(platformEntry.ImagePlatform);
            string? buildContextDirectoryPath = Path.GetDirectoryName(dockerfileFilePath);

            if (!File.Exists(dockerfileFilePath) || buildContextDirectoryPath is null)
            {
                missingDockerfilePaths.Add(dockerfileFilePath);
                continue;
            }

            IReadOnlyDictionary<string, string> manifestBuildArgs = platformEntry.ImagePlatform.BuildArgs;
            buildSteps.Add(new BuildStep(
                Key: platformEntry.Key,
                Repo: platformEntry.Repo,
                Platform: platformEntry.ImagePlatform.Platform,
                DockerfileFilePath: dockerfileFilePath,
                BuildContextDirectoryPath: buildContextDirectoryPath,
                ImageReferences: [.. platformEntry.GetPlatformReferences()],
                ManifestBuildArgs: manifestBuildArgs,
                CliBuildArgOverrides: buildArgOverrides,
                EffectiveBuildArgs: manifestBuildArgs.WithOverrides(buildArgOverrides),
                NoCache: noCache,
                DockerBuildOptions: dockerBuildOptions));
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

    private static List<string> CreateBuildArguments(BuildStep step, IReadOnlyList<string> tags)
    {
        List<string> arguments = ["build", "--platform", step.Platform];

        if (step.NoCache)
        {
            arguments.Add("--no-cache");
        }

        foreach (string tag in tags)
        {
            arguments.AddRange(["-t", tag]);
        }

        arguments.AddRange(["-f", step.DockerfileFilePath]);

        foreach ((string key, string value) in step.EffectiveBuildArgs)
        {
            arguments.AddRange(["--build-arg", $"{key}={value}"]);
        }

        arguments.AddRange(step.DockerBuildOptions);
        arguments.Add(step.BuildContextDirectoryPath);
        return arguments;
    }

    private async Task RunDockerCheckedAsync(
        string[] arguments,
        IReadOnlyDictionary<string, string>? environment,
        LogLevel logLevel,
        CancellationToken cancellationToken)
    {
        ProcessTextOutput processOutput = await RunDockerProcessAsync(
            arguments: arguments,
            environment: environment,
            logLevel: logLevel,
            cancellationToken: cancellationToken);

        if (processOutput.ExitStatus.ExitCode != 0)
        {
            throw new DockerCommandException(arguments, processOutput.ExitStatus.ExitCode);
        }
    }

    private Task<ProcessTextOutput> RunDockerProcessAsync(
        string[] arguments,
        IReadOnlyDictionary<string, string>? environment,
        LogLevel logLevel,
        CancellationToken cancellationToken)
    {
        string argumentsText = string.Join(' ', arguments);
        string environmentText = environment is null
            ? "[]"
            : $"[{string.Join(", ", environment.Select(pair => $"{pair.Key}={pair.Value}"))}]";

        logger.Log(logLevel, "Running: docker {Arguments} (env: {Environment})", argumentsText, environmentText);

        return processRunner.RunAsync(
            fileName: "docker",
            arguments: arguments,
            environment: environment,
            onOutputLine: line => Console.WriteLine(line.Content),
            cancellationToken: cancellationToken);
    }

    private static ImageManifest CreatePushedManifest(
        BuildStep step,
        RepositoryLocation targetLocation,
        string digest) =>
        new()
        {
            Registry = targetLocation.Registry,
            Repository = targetLocation.Repository,
            Digest = digest,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };
}

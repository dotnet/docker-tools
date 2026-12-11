// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;
using Microsoft.DotNet.ImageBuilder.Oras;
using OrasProject.Oras.Exceptions;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.CheckBaseImages;

internal sealed class CheckBaseImagesCommand(
    IOrasService orasService,
    ImageInfoMetadataService imageInfoMetadataService,
    TextWriter output) : ICommand
{
    private const int MaxConcurrency = 8;

    private sealed record BaseImageCheckResult(bool IsStale, string? Reason)
    {
        public static BaseImageCheckResult UpToDate { get; } = new(IsStale: false, Reason: null);

        public static BaseImageCheckResult CreateStale(string reason) => new(IsStale: true, Reason: reason);
    }

    public Command GetCliCommand()
    {
        Command command = new(
            name: "checkBaseImages",
            description: "Checks whether published images have up-to-date base images (preview)");
        command.AddOptions(CheckBaseImagesOptions.GetCliArguments(), CheckBaseImagesOptions.GetCliOptions());
        command.SetAction((parseResult, ct) => ExecuteAsync(CheckBaseImagesOptions.Parse(parseResult), ct));
        return command;
    }

    private async Task ExecuteAsync(CheckBaseImagesOptions options, CancellationToken cancellationToken)
    {
        ManifestFile manifestFile = ManifestSerializer.Load(options.ManifestFilePath);
        DependencyGraph dependencyGraph = manifestFile.Manifest.CreateDependencyGraph();

        string registry = manifestFile.Manifest.GetRegistry(options.RegistryOverride)
            ?? throw new ImageBuilderConfigurationException("No target registry is set."
                + $" Specify {CheckBaseImagesOptions.RegistryOverrideOption.Name} or set 'registry' in the manifest.");

        RegistryTarget registryTarget = new(registry: registry, repoPrefix: options.RepoPrefix);

        PlatformKey[] targetKeys = options.SelectedPlatformKeys.Length > 0
            ? options.SelectedPlatformKeys
            : dependencyGraph.Platforms.Keys.ToArray();

        List<PlatformKey> orderedKeys = dependencyGraph.GetBuildOrder(targetKeys, includeDependencies: true);
        Dictionary<PlatformKey, BaseImageCheckResult> checkResults = await CheckPlatformsAsync(
            dependencyGraph,
            orderedKeys,
            registryTarget,
            cancellationToken);

        HashSet<PlatformKey> checkedKeys = orderedKeys.ToHashSet();
        DependencyTreeWriter.Write(
            output,
            dependencyGraph,
            shouldInclude: checkedKeys.Contains,
            formatNode: platformKey =>
                checkResults[platformKey] is { IsStale: true, Reason: string reason }
                    ? $"{platformKey} [stale: {reason}]"
                    : platformKey.ToString());
    }

    private async Task<Dictionary<PlatformKey, BaseImageCheckResult>> CheckPlatformsAsync(
        DependencyGraph dependencyGraph,
        IReadOnlyList<PlatformKey> orderedKeys,
        RegistryTarget registryTarget,
        CancellationToken cancellationToken)
    {
        using SemaphoreSlim concurrencyGate = new(initialCount: MaxConcurrency, maxCount: MaxConcurrency);
        ConcurrentDictionary<string, Lazy<Task<string?>>> liveDigestCache = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<PlatformKey, Task<BaseImageCheckResult>> platformTasks = [];

        // orderedKeys is in topological order, so every dependency task already exists before its dependents.
        foreach (PlatformKey platformKey in orderedKeys)
        {
            Task<BaseImageCheckResult>[] dependencyTasks = dependencyGraph.Dependencies[platformKey]
                .Select(dependencyKey => platformTasks[dependencyKey])
                .ToArray();

            platformTasks[platformKey] = CheckPlatformAfterDependenciesAsync(
                dependencyGraph,
                platformKey,
                dependencyTasks,
                registryTarget,
                concurrencyGate,
                liveDigestCache,
                cancellationToken);
        }

        await Task.WhenAll(platformTasks.Values);

        return platformTasks.ToDictionary(pair => pair.Key, pair => pair.Value.Result);
    }

    private async Task<BaseImageCheckResult> CheckPlatformAfterDependenciesAsync(
        DependencyGraph dependencyGraph,
        PlatformKey platformKey,
        IReadOnlyList<Task<BaseImageCheckResult>> dependencyTasks,
        RegistryTarget registryTarget,
        SemaphoreSlim concurrencyGate,
        ConcurrentDictionary<string, Lazy<Task<string?>>> liveDigestCache,
        CancellationToken cancellationToken)
    {
        BaseImageCheckResult[] dependencyResults = await Task.WhenAll(dependencyTasks);
        if (dependencyResults.Any(result => result.IsStale))
        {
            return BaseImageCheckResult.CreateStale("upstream");
        }

        await concurrencyGate.WaitAsync(cancellationToken);
        try
        {
            return await CheckPlatformRegistryStateAsync(
                dependencyGraph,
                platformKey,
                registryTarget,
                liveDigestCache,
                cancellationToken);
        }
        finally
        {
            concurrencyGate.Release();
        }
    }

    private async Task<BaseImageCheckResult> CheckPlatformRegistryStateAsync(
        DependencyGraph dependencyGraph,
        PlatformKey platformKey,
        RegistryTarget registryTarget,
        ConcurrentDictionary<string, Lazy<Task<string?>>> liveDigestCache,
        CancellationToken cancellationToken)
    {
        PlatformEntry platformEntry = dependencyGraph.Platforms[platformKey];
        if (platformEntry.ImagePlatform.Tags.Length == 0)
        {
            return BaseImageCheckResult.CreateStale("no tags");
        }

        string publishedReference = registryTarget
            .GetRepositoryLocation(platformEntry.Repo)
            .WithTag(platformEntry.ImagePlatform.Tags[0]);

        IReadOnlyDictionary<string, string>? recordedBaseImages;
        try
        {
            recordedBaseImages = await imageInfoMetadataService.GetLatestBaseImagesAsync(
                publishedReference,
                cancellationToken);
        }
        catch (Exception ex) when (IsNotFoundException(ex))
        {
            return BaseImageCheckResult.CreateStale("missing image");
        }

        if (recordedBaseImages is null)
        {
            return BaseImageCheckResult.CreateStale("missing metadata");
        }

        Dictionary<string, string> parentReferenceOverrides = CreateDependencyLookupOverrides(
            dependencyGraph,
            platformKey,
            registryTarget);

        foreach ((string baseImageReference, string recordedDigest) in recordedBaseImages)
        {
            string lookupReference = parentReferenceOverrides.TryGetValue(baseImageReference, out string? targetReference)
                ? targetReference
                : baseImageReference;

            string? liveDigest = await GetCachedLiveDigestAsync(
                lookupReference,
                liveDigestCache,
                cancellationToken);

            if (liveDigest is null || !string.Equals(liveDigest, recordedDigest, StringComparison.OrdinalIgnoreCase))
            {
                return BaseImageCheckResult.CreateStale("base updated");
            }
        }

        return BaseImageCheckResult.UpToDate;
    }

    private static Dictionary<string, string> CreateDependencyLookupOverrides(
        DependencyGraph dependencyGraph,
        PlatformKey platformKey,
        RegistryTarget registryTarget)
    {
        Dictionary<string, string> overrides = [];

        foreach (PlatformKey dependencyKey in dependencyGraph.Dependencies[platformKey])
        {
            PlatformEntry parentEntry = dependencyGraph.Platforms[dependencyKey];
            RepositoryLocation targetLocation = registryTarget.GetRepositoryLocation(parentEntry.Repo);

            foreach (ImageReference canonicalReference in parentEntry.GetPlatformReferences())
            {
                string targetReference = BuildMetadataParser.NormalizeImageReference(
                    targetLocation.WithTag(canonicalReference.Tag));

                string normalizedCanonical = BuildMetadataParser.NormalizeImageReference(
                    (canonicalReference with { Registry = canonicalReference.Registry ?? registryTarget.Registry }).ToString());
                overrides[normalizedCanonical] = targetReference;

                string normalizedRaw = BuildMetadataParser.NormalizeImageReference(canonicalReference.ToString());
                overrides[normalizedRaw] = targetReference;
            }
        }

        return overrides;
    }

    private Task<string?> GetCachedLiveDigestAsync(
        string imageReference,
        ConcurrentDictionary<string, Lazy<Task<string?>>> liveDigestCache,
        CancellationToken cancellationToken)
    {
        Lazy<Task<string?>> lazyTask = liveDigestCache.GetOrAdd(
            imageReference,
            reference => new Lazy<Task<string?>>(
                () => GetLiveDigestAsync(reference, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication));

        return lazyTask.Value;
    }

    private async Task<string?> GetLiveDigestAsync(string imageReference, CancellationToken cancellationToken)
    {
        try
        {
            Descriptor descriptor = await orasService.GetDescriptorAsync(imageReference, cancellationToken);
            return descriptor.Digest;
        }
        catch (Exception ex) when (IsNotFoundException(ex))
        {
            return null;
        }
    }

    private static bool IsNotFoundException(Exception ex) =>
        ex is NotFoundException or HttpRequestException { StatusCode: HttpStatusCode.NotFound };
}

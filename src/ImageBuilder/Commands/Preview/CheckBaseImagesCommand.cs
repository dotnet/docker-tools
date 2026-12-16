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
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;
using Microsoft.DotNet.ImageBuilder.Oras;
using OrasProject.Oras.Exceptions;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal sealed class CheckBaseImagesCommand(
    IOrasService orasService,
    ImageInfoMetadataService imageInfoMetadataService,
    TextWriter output) : ICommand
{
    private const int MaxConcurrency = 8;

    private static readonly Argument<string> ManifestArgument = new("Manifest")
    {
        Description = "Path to the manifest file"
    };

    private static readonly Option<PlatformKey[]> KeyOption = PreviewCliOptions.CreatePlatformKeyOption(
        $"(Repeatable) Platform key(s) to check ({PlatformKey.Format}). Run `list` to see available keys."
        + " If omitted, all platforms in the manifest will be checked.");

    private static readonly Option<string?> RegistryOverrideOption = new("--registry-override")
    {
        Description = "Registry to check images in instead of the manifest registry"
    };

    private static readonly Option<string?> RepoPrefixOption = new("--repo-prefix")
    {
        Description = "Prefix to add to repository names when checking"
    };

    private static readonly Option<string?> MirrorRegistryOption = new("--mirror-registry")
    {
        Description = "Mirror registry prefix (e.g. 'myacr.azurecr.io/mirror/') to use when checking external base images"
    };

    private enum BaseImageStatus
    {
        UpToDate,
        Stale,
        Unknown,
        InvalidMetadata
    }

    private sealed record BaseImageCheckResult(BaseImageStatus Status, string? Reason)
    {
        public static BaseImageCheckResult UpToDate { get; } = new(BaseImageStatus.UpToDate, Reason: null);
    }

    public Command GetCliCommand()
    {
        Command command = new(
            name: "checkBaseImages",
            description: "Checks whether published images have up-to-date base images (preview)")
        {
            ManifestArgument,
            KeyOption,
            RegistryOverrideOption,
            RepoPrefixOption,
            MirrorRegistryOption
        };

        command.SetAction((parseResult, cancellationToken) => ExecuteAsync(
            manifestFilePath: parseResult.GetRequiredValue(ManifestArgument),
            selectedPlatformKeys: parseResult.GetValue(KeyOption) ?? [],
            registryOverride: parseResult.GetValue(RegistryOverrideOption),
            repoPrefix: parseResult.GetValue(RepoPrefixOption) ?? string.Empty,
            mirrorRegistry: parseResult.GetValue(MirrorRegistryOption),
            cancellationToken: cancellationToken));

        return command;
    }

    private async Task ExecuteAsync(
        string manifestFilePath,
        PlatformKey[] selectedPlatformKeys,
        string? registryOverride,
        string repoPrefix,
        string? mirrorRegistry,
        CancellationToken cancellationToken)
    {
        ManifestFile manifestFile = ManifestSerializer.Load(manifestFilePath);
        DependencyGraph dependencyGraph = manifestFile.Manifest.CreateDependencyGraph();

        string registry = RegistryTarget.GetRegistry(manifestFile.Manifest, registryOverride)
            ?? throw new ImageBuilderConfigurationException("No target registry is set."
                + $" Specify {RegistryOverrideOption.Name} or set 'registry' in the manifest.");

        RegistryTarget registryTarget = new(registry: registry, repoPrefix: repoPrefix);
        string? manifestRegistry = string.IsNullOrWhiteSpace(manifestFile.Manifest.Registry)
            ? null
            : RegistryTarget.NormalizeRegistry(manifestFile.Manifest.Registry);
        string? normalizedMirrorPrefix = NormalizeMirrorPrefix(mirrorRegistry);

        PlatformKey[] targetKeys = selectedPlatformKeys.Length > 0
            ? selectedPlatformKeys
            : dependencyGraph.Platforms.Keys.ToArray();

        List<PlatformKey> orderedKeys = dependencyGraph.GetBuildOrder(targetKeys, includeDependencies: true);

        using SemaphoreSlim concurrencyGate = new(initialCount: MaxConcurrency, maxCount: MaxConcurrency);
        BaseImageChecker checker = new(
            orasService,
            imageInfoMetadataService,
            dependencyGraph,
            registryTarget,
            manifestRegistry,
            normalizedMirrorPrefix,
            concurrencyGate);

        Dictionary<PlatformKey, BaseImageCheckResult> checkResults =
            await checker.CheckAllAsync(orderedKeys, cancellationToken);

        HashSet<PlatformKey> checkedKeys = orderedKeys.ToHashSet();
        DependencyTreeWriter.Write(
            output,
            dependencyGraph,
            shouldInclude: checkedKeys.Contains,
            formatNode: platformKey => FormatNode(platformKey, checkResults[platformKey]));

        PlatformKey[] invalidMetadataKeys = orderedKeys
            .Where(key => checkResults[key].Status == BaseImageStatus.InvalidMetadata)
            .ToArray();

        if (invalidMetadataKeys.Length > 0)
        {
            string details = string.Join(
                Environment.NewLine,
                invalidMetadataKeys.Select(key => $"{key}: {checkResults[key].Reason}"));
            throw new InvalidDataException($"Invalid image-info metadata found:{Environment.NewLine}{details}");
        }
    }

    private static string FormatNode(PlatformKey platformKey, BaseImageCheckResult result) =>
        result.Status switch
        {
            BaseImageStatus.UpToDate => platformKey.ToString(),
            BaseImageStatus.Stale => $"{platformKey} [stale: {result.Reason}]",
            BaseImageStatus.Unknown => $"{platformKey} [unknown: {result.Reason}]",
            BaseImageStatus.InvalidMetadata => $"{platformKey} [invalid metadata]",
            _ => throw new InvalidOperationException($"Unexpected base image check status '{result.Status}'.")
        };

    private static string? NormalizeMirrorPrefix(string? mirrorRegistry)
    {
        if (string.IsNullOrWhiteSpace(mirrorRegistry))
        {
            return null;
        }

        string trimmed = mirrorRegistry.Trim().TrimEnd('/');
        return $"{trimmed}/";
    }

    private sealed class BaseImageChecker(
        IOrasService orasService,
        ImageInfoMetadataService imageInfoMetadataService,
        DependencyGraph dependencyGraph,
        RegistryTarget registryTarget,
        string? manifestRegistry,
        string? mirrorPrefix,
        SemaphoreSlim concurrencyGate)
    {
        private readonly ParentImageReferenceMap _parentReferenceMap = new(dependencyGraph, registryTarget);
        private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _liveDigestCache =
            new(StringComparer.Ordinal);

        public async Task<Dictionary<PlatformKey, BaseImageCheckResult>> CheckAllAsync(
            IReadOnlyList<PlatformKey> orderedKeys,
            CancellationToken cancellationToken)
        {
            Dictionary<PlatformKey, Task<BaseImageCheckResult>> platformTasks = [];

            // orderedKeys is in topological order, so every dependency task already exists before its dependents.
            foreach (PlatformKey platformKey in orderedKeys)
            {
                Task<BaseImageCheckResult>[] dependencyTasks = dependencyGraph.Dependencies[platformKey]
                    .Select(dependencyKey => platformTasks[dependencyKey])
                    .ToArray();

                platformTasks[platformKey] = CheckPlatformAfterDependenciesAsync(
                    platformKey,
                    dependencyTasks,
                    cancellationToken);
            }

            await Task.WhenAll(platformTasks.Values);

            return platformTasks.ToDictionary(pair => pair.Key, pair => pair.Value.Result);
        }

        private async Task<BaseImageCheckResult> CheckPlatformAfterDependenciesAsync(
            PlatformKey platformKey,
            IReadOnlyList<Task<BaseImageCheckResult>> dependencyTasks,
            CancellationToken cancellationToken)
        {
            BaseImageCheckResult[] dependencyResults = await Task.WhenAll(dependencyTasks);
            if (dependencyResults.Any(result => result.Status == BaseImageStatus.Stale))
            {
                return new BaseImageCheckResult(BaseImageStatus.Stale, "upstream");
            }

            // Do not short-circuit when an upstream dependency is Unknown: checking this platform's
            // own recorded base digests still verifies it against the current published parent digest.
            await concurrencyGate.WaitAsync(cancellationToken);
            try
            {
                return await CheckPlatformRegistryStateAsync(platformKey, cancellationToken);
            }
            finally
            {
                concurrencyGate.Release();
            }
        }

        private async Task<BaseImageCheckResult> CheckPlatformRegistryStateAsync(
            PlatformKey platformKey,
            CancellationToken cancellationToken)
        {
            PlatformEntry platformEntry = dependencyGraph.Platforms[platformKey];
            if (platformEntry.ImagePlatform.Tags.Length == 0)
            {
                return new BaseImageCheckResult(BaseImageStatus.Unknown, "no tags");
            }

            string publishedReference = registryTarget
                .GetRepositoryLocation(platformEntry.Repo)
                .WithTag(platformEntry.ImagePlatform.Tags[0]);

            ImageInfo? imageInfo;
            try
            {
                imageInfo = await imageInfoMetadataService.GetLatestAsync(publishedReference, cancellationToken);
            }
            catch (Exception ex) when (IsNotFoundException(ex))
            {
                return new BaseImageCheckResult(BaseImageStatus.Stale, "not published");
            }
            catch (InvalidDataException ex)
            {
                return new BaseImageCheckResult(BaseImageStatus.InvalidMetadata, ex.Message);
            }

            if (imageInfo is null)
            {
                return new BaseImageCheckResult(BaseImageStatus.Unknown, "missing metadata");
            }

            foreach (BaseImage baseImage in imageInfo.BaseImages)
            {
                string lookupReference = GetLookupReference(platformKey, baseImage.Reference);

                // Base image metadata records the top-level manifest/index digest for a base
                // image tag, which matches the descriptor digest returned by ORAS.
                string? liveDigest = await GetCachedLiveDigestAsync(lookupReference, cancellationToken);

                if (liveDigest is null)
                {
                    return new BaseImageCheckResult(BaseImageStatus.Stale, $"base missing: {baseImage.Reference}");
                }

                if (!string.Equals(liveDigest, baseImage.Digest, StringComparison.OrdinalIgnoreCase))
                {
                    return new BaseImageCheckResult(BaseImageStatus.Stale, $"base updated: {baseImage.Reference}");
                }
            }

            return BaseImageCheckResult.UpToDate;
        }

        private string GetLookupReference(PlatformKey platformKey, string canonicalReference)
        {
            if (_parentReferenceMap.TryMapCanonicalToTarget(
                platformKey: platformKey,
                canonicalReference: canonicalReference,
                out string? targetReference))
            {
                return targetReference;
            }

            if (mirrorPrefix is null)
            {
                return canonicalReference;
            }

            ImageName parsed = ImageName.ParseNormalized(canonicalReference);
            if (manifestRegistry is not null
                && string.Equals(parsed.Registry, manifestRegistry, StringComparison.OrdinalIgnoreCase))
            {
                return canonicalReference;
            }

            string mirroredPath = string.Equals(parsed.Registry, DockerHelper.DockerHubRegistry, StringComparison.OrdinalIgnoreCase)
                ? DockerHelper.TrimRegistry(canonicalReference, parsed.Registry)
                : canonicalReference;

            return $"{mirrorPrefix}{mirroredPath}";
        }

        private Task<string?> GetCachedLiveDigestAsync(
            string imageReference,
            CancellationToken cancellationToken)
        {
            Lazy<Task<string?>> lazyTask = _liveDigestCache.GetOrAdd(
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
}

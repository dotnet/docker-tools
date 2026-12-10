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

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal sealed class PublishCommand(
    RegistryAuthenticator registryAuthenticator,
    ImageIndexCreator imageIndexCreator,
    ImageCopier imageCopier,
    ILogger<PublishCommand> logger) : ICommand
{
    private const int MaxConcurrency = 8;

    public Command GetCliCommand()
    {
        Command command = new(name: "publish", description: "Experimental publish command for V2 manifests (preview)");
        command.AddOptions(PublishOptions.GetCliArguments(), PublishOptions.GetCliOptions());
        command.SetAction((parseResult, ct) => ExecuteAsync(PublishOptions.Parse(parseResult), ct));
        return command;
    }

    private async Task ExecuteAsync(PublishOptions options, CancellationToken cancellationToken)
    {
        ManifestFile manifestFile = ManifestSerializer.Load(options.ManifestFilePath);
        string destinationRegistry = manifestFile.Manifest.GetRegistry(options.RegistryOverride)
            ?? throw new ImageBuilderConfigurationException("No target registry is set."
                + $" Specify {PublishOptions.RegistryOverrideOption.Name} or set 'registry' in the manifest.");
        ImageArtifactDetails artifactDetails = LoadAndMergeImageArtifactDetails(options.InputDirectoryPath);
        PublishPlan publishPlan = PublishPlanner.CreatePlan(
            manifestFile.Manifest,
            artifactDetails,
            new RegistryTarget(registry: destinationRegistry, repoPrefix: options.RepoPrefix));

        // Create OCI image indexes in the staging registry first so future pre-publish steps
        // (such as signing or attaching metadata referrers) can operate on both image manifests
        // and image indexes before they are copied to the publish registry.
        IReadOnlyList<StagedImageIndex> stagedImageIndexes =
            await StageImageIndexesAsync(publishPlan.PendingImageIndexes, cancellationToken);

        Dictionary<string, ImageManifest> publishedImageManifests = await CopyAllAsync(
            publishPlan.StagedImageManifests,
            imageCopier.CopyImageManifestAsync,
            cancellationToken);

        Dictionary<string, ImageIndex> publishedImageIndexes = await CopyAllAsync(
            [.. stagedImageIndexes, .. publishPlan.StagedImageIndexes],
            imageCopier.CopyImageIndexAsync,
            cancellationToken);

        if (!string.IsNullOrWhiteSpace(options.OutputFilePath))
        {
            ImageArtifactDetails publishedArtifactDetails = new()
            {
                Manifests = publishedImageManifests,
                Indexes = publishedImageIndexes,
            };
            FileInfo writtenFile = ImageArtifactDetailsIO.WriteFile(publishedArtifactDetails, options.OutputFilePath);
            logger.LogInformation("Wrote published image artifact details to {OutputPath}", writtenFile.FullName);
        }
    }

    private ImageArtifactDetails LoadAndMergeImageArtifactDetails(string inputDirectoryPath)
    {
        string fullInputDirectoryPath = Path.GetFullPath(inputDirectoryPath);
        string[] inputFilePaths = Directory
            .EnumerateFiles(fullInputDirectoryPath, "*.json", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToArray();

        if (inputFilePaths.Length == 0)
        {
            throw new ImageBuilderConfigurationException(
                $"No JSON image artifact details files were found in '{fullInputDirectoryPath}'.");
        }

        List<ImageArtifactDetails> artifactDetails = [];
        foreach (string inputFilePath in inputFilePaths)
        {
            artifactDetails.Add(ImageArtifactDetailsSerializer.Load(inputFilePath));
            logger.LogInformation("Loaded image artifact details from {Path}", inputFilePath);
        }

        return ImageArtifactDetails.Merge(artifactDetails);
    }

    private async Task<IReadOnlyList<StagedImageIndex>> StageImageIndexesAsync(
        IReadOnlyList<PendingImageIndex> pendingImageIndexes,
        CancellationToken cancellationToken)
    {
        List<StagedImageIndex> stagedImageIndexes = [];

        // Groups by normalized staging registry (typically one) sequentially so each Docker login session is scoped cleanly.
        foreach (IGrouping<string, PendingImageIndex> group in pendingImageIndexes.GroupBy(pendingImageIndex => pendingImageIndex.Staging.Registry))
        {
            await using IAsyncDisposable _ = await registryAuthenticator.LoginAsync(group.Key, cancellationToken);

            (List<(PendingImageIndex Item, StagedImageIndex Result)> succeeded, List<(PendingImageIndex Item, Exception Exception)> failures) =
                await RunConcurrentlyAsync(group, StageImageIndexAsync, cancellationToken);

            if (failures.Count > 0)
            {
                throw CreateImageIndexCreationFailureException(failures);
            }

            stagedImageIndexes.AddRange(succeeded.Select(entry => entry.Result));
        }

        return stagedImageIndexes;
    }

    private InvalidOperationException CreateImageIndexCreationFailureException(
        List<(PendingImageIndex PendingImageIndex, Exception Exception)> failures)
    {
        foreach ((PendingImageIndex pendingImageIndex, Exception exception) in failures)
        {
            logger.LogError(
                exception,
                "Failed to create image index '{Key}' -> '{Staging}' [{Tags}]",
                pendingImageIndex.Key,
                pendingImageIndex.Staging,
                string.Join(", ", pendingImageIndex.Tags));
        }

        return new InvalidOperationException($"""
            Failed to create {failures.Count} image index(es):
            {string.Join(
                Environment.NewLine,
                failures.Select(failure =>
                    $"- '{failure.PendingImageIndex.Key}' -> '{failure.PendingImageIndex.Staging}' [{string.Join(", ", failure.PendingImageIndex.Tags)}]: {failure.Exception.Message}"))}
            """);
    }

    private async Task<StagedImageIndex> StageImageIndexAsync(
        PendingImageIndex pendingImageIndex,
        CancellationToken cancellationToken)
    {
        string digest = await imageIndexCreator.CreateImageIndexAsync(
            repository: pendingImageIndex.Staging,
            tags: pendingImageIndex.Tags,
            manifestDigests: pendingImageIndex.ManifestDigests,
            cancellationToken: cancellationToken);

        return new StagedImageIndex(
            Key: pendingImageIndex.Key,
            Source: pendingImageIndex.Staging,
            Destination: pendingImageIndex.Destination,
            Digest: digest,
            Tags: pendingImageIndex.Tags,
            ManifestDigests: pendingImageIndex.ManifestDigests);
    }

    private async Task<Dictionary<string, TPublished>> CopyAllAsync<TStaged, TPublished>(
        IReadOnlyList<TStaged> stagedItems,
        Func<TStaged, CancellationToken, Task<TPublished>> copyAsync,
        CancellationToken cancellationToken)
        where TStaged : IStagedArtifact
        where TPublished : class
    {
        (List<(TStaged Item, TPublished Result)> succeeded, List<(TStaged Item, Exception Exception)> failures) =
            await RunConcurrentlyAsync(stagedItems, copyAsync, cancellationToken);

        if (failures.Count > 0)
        {
            throw CreateCopyFailureException(failures);
        }

        return succeeded.ToDictionary(entry => entry.Item.Key.ToString(), entry => entry.Result);
    }

    private InvalidOperationException CreateCopyFailureException<TStaged>(
        List<(TStaged StagedArtifact, Exception Exception)> failures)
        where TStaged : IStagedArtifact
    {
        foreach ((TStaged stagedArtifact, Exception exception) in failures)
        {
            logger.LogError(
                exception,
                "Failed to copy '{Source}' -> '{Destination}' [{Tags}]",
                stagedArtifact.Source.WithDigest(stagedArtifact.Digest),
                stagedArtifact.Destination,
                string.Join(", ", stagedArtifact.Tags));
        }

        return new InvalidOperationException($"""
            Failed to copy {failures.Count} image(s):
            {string.Join(
                Environment.NewLine,
                failures.Select(failure =>
                    $"- '{failure.StagedArtifact.Source.WithDigest(failure.StagedArtifact.Digest)}' -> '{failure.StagedArtifact.Destination}' [{string.Join(", ", failure.StagedArtifact.Tags)}]: {failure.Exception.Message}"))}
            """);
    }

    private static async Task<(List<(TItem Item, TResult Result)> Succeeded, List<(TItem Item, Exception Exception)> Failures)>
        RunConcurrentlyAsync<TItem, TResult>(
            IEnumerable<TItem> items,
            Func<TItem, CancellationToken, Task<TResult>> action,
            CancellationToken cancellationToken)
            where TResult : class
    {
        TItem[] itemArray = items.ToArray();
        TResult?[] results = new TResult?[itemArray.Length];
        Exception?[] exceptions = new Exception?[itemArray.Length];

        ParallelOptions parallelOptions = new()
        {
            MaxDegreeOfParallelism = MaxConcurrency,
            CancellationToken = cancellationToken,
        };

        await Parallel.ForEachAsync(
            Enumerable.Range(0, itemArray.Length),
            parallelOptions,
            async (index, ct) =>
            {
                try
                {
                    results[index] = await action(itemArray[index], ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    exceptions[index] = ex;
                }
            });

        List<(TItem Item, TResult Result)> succeeded = [];
        List<(TItem Item, Exception Exception)> failures = [];

        for (int index = 0; index < itemArray.Length; index++)
        {
            if (exceptions[index] is { } exception)
            {
                failures.Add((itemArray[index], exception));
            }
            else if (results[index] is { } result)
            {
                succeeded.Add((itemArray[index], result));
            }
        }

        return (succeeded, failures);
    }
}

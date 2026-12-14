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
using Microsoft.DotNet.ImageBuilder.Oras;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal sealed class PublishCommand(
    DockerCli dockerCli,
    IOrasService orasService,
    ICopyImageService copyImageService,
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

        string destinationRegistry = RegistryTarget.GetRegistry(manifestFile.Manifest, options.RegistryOverride)
            ?? throw new ImageBuilderConfigurationException("No target registry is set."
                + $" Specify {PublishOptions.RegistryOverrideOption.Name} or set 'registry' in the manifest.");

        ImageArtifactDetails artifactDetails = LoadAndMergeImageArtifactDetails(options.InputDirectoryPath);

        PublishPlan publishPlan = PublishPlan.Create(
            manifestFile.Manifest,
            artifactDetails,
            new RegistryTarget(registry: destinationRegistry, repoPrefix: options.RepoPrefix));

        // Create OCI image indexes in the staging registry first so future pre-publish steps
        // (such as signing or attaching metadata referrers) can operate on both image manifests
        // and image indexes before they are copied to the publish registry.
        IReadOnlyList<StagedImageIndex> stagedImageIndexes =
            await StageImageIndexesAsync(publishPlan.PendingImageIndexes, cancellationToken);

        await CopyArtifactsAsync(publishPlan.StagedImageManifests, cancellationToken);

        List<StagedImageIndex> allStagedImageIndexes = [.. stagedImageIndexes, .. publishPlan.StagedImageIndexes];
        await CopyArtifactsAsync(allStagedImageIndexes, cancellationToken);

        if (!string.IsNullOrWhiteSpace(options.OutputFilePath))
        {
            ImageArtifactDetails publishedArtifactDetails = new()
            {
                Manifests = publishPlan.StagedImageManifests.ToDictionary(
                    manifest => manifest.Key.ToString(),
                    manifest => manifest.ToImageManifest()),
                Indexes = allStagedImageIndexes.ToDictionary(
                    index => index.Key.ToString(),
                    index => index.ToImageIndex()),
            };

            FileInfo writtenFile = ImageArtifactDetailsSerializer.Save(publishedArtifactDetails, options.OutputFilePath);
            logger.LogInformation("Wrote published image artifact details to {OutputPath}", writtenFile.FullName);
        }
    }

    private ImageArtifactDetails LoadAndMergeImageArtifactDetails(string inputDirectoryPath)
    {
        string[] inputFilePaths = ImageArtifactDetailsSerializer.FindJsonFiles(inputDirectoryPath);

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
        IEnumerable<IGrouping<string, PendingImageIndex>> pendingIndexesByRegistry =
            pendingImageIndexes.GroupBy(pendingImageIndex => pendingImageIndex.Staging.Registry);

        foreach (IGrouping<string, PendingImageIndex> registryGroup in pendingIndexesByRegistry)
        {
            await using IAsyncDisposable _ = await dockerCli.LoginAsync(registryGroup.Key, cancellationToken);

            (List<StagedImageIndex> succeeded, List<(PendingImageIndex Item, Exception Exception)> failures) =
                await TaskHelper.RunConcurrentlyAsync(
                    registryGroup,
                    MaxConcurrency,
                    async (pendingImageIndex, ct) =>
                    {
                        logger.LogInformation(
                            "Creating image index {Repository} [{Tags}] from {PlatformCount} platform(s)",
                            pendingImageIndex.Staging,
                            string.Join(", ", pendingImageIndex.Tags),
                            pendingImageIndex.ManifestDigests.Count);

                        string[] tagReferences = pendingImageIndex.Tags.Select(pendingImageIndex.Staging.WithTag).ToArray();
                        string[] manifestReferences = pendingImageIndex.ManifestDigests.Select(pendingImageIndex.Staging.WithDigest).ToArray();

                        await dockerCli.CreateImageIndexAsync(
                            tagReferences: tagReferences,
                            manifestReferences: manifestReferences,
                            cancellationToken: ct);

                        Descriptor descriptor = await orasService.GetDescriptorAsync(tagReferences[0], ct);
                        return StagedImageIndex.FromPending(pendingImageIndex, descriptor.Digest);
                    },
                    cancellationToken);

            ThrowIfFailed(
                operationDescription: "create image index",
                failures: failures,
                describeItem: pending => $"'{pending.Key}' -> '{pending.Staging}' [{string.Join(", ", pending.Tags)}]");

            stagedImageIndexes.AddRange(succeeded);
        }

        return stagedImageIndexes;
    }

    private async Task CopyArtifactsAsync(
        IReadOnlyList<IStagedArtifact> stagedArtifacts,
        CancellationToken cancellationToken)
    {
        List<(IStagedArtifact Item, Exception Exception)> failures = await TaskHelper.RunConcurrentlyAsync(
            stagedArtifacts,
            MaxConcurrency,
            CopyArtifactAsync,
            cancellationToken);

        ThrowIfFailed(
            operationDescription: "copy image",
            failures: failures,
            describeItem: artifact => $"'{artifact.Source.WithDigest(artifact.Digest)}' -> '{artifact.Destination}' [{string.Join(", ", artifact.Tags)}]");
    }

    private async Task CopyArtifactAsync(IStagedArtifact stagedArtifact, CancellationToken cancellationToken)
    {
        RepositoryLocation destination = stagedArtifact.Destination;
        string digest = stagedArtifact.Digest;

        if (stagedArtifact.IsAlreadyAtDestination)
        {
            logger.LogInformation(
                "Skipping copy for {ArtifactKey}: source and destination are identical ({Location}@{Digest})",
                stagedArtifact.Key.ToString(),
                destination,
                digest);
            return;
        }

        string sourceDigestRef = $"{stagedArtifact.Source.Repository}@{digest}";
        string[] destinationTagNames = stagedArtifact.Tags.Select(tag => $"{destination.Repository}:{tag}").ToArray();

        logger.LogInformation(
            "Copying {SourceReference} -> {DestinationRegistry} [{DestinationTags}]",
            stagedArtifact.Source.WithDigest(digest),
            destination.Registry,
            string.Join(", ", destinationTagNames));

        await copyImageService.ImportImageAsync(
            destTagNames: destinationTagNames,
            destAcrName: destination.Registry,
            srcTagName: sourceDigestRef,
            copyReferrers: true,
            cancellationToken: cancellationToken,
            srcRegistryName: stagedArtifact.Source.Registry);
    }

    private void ThrowIfFailed<TItem>(
        string operationDescription,
        List<(TItem Item, Exception Exception)> failures,
        Func<TItem, string> describeItem)
    {
        if (failures.Count == 0)
        {
            return;
        }

        foreach ((TItem item, Exception exception) in failures)
        {
            logger.LogError(exception, "Failed to {Operation} {Item}", operationDescription, describeItem(item));
        }

        string failureLines = string.Join(
            Environment.NewLine,
            failures.Select(failure => $"- {describeItem(failure.Item)}: {failure.Exception.Message}"));

        throw new InvalidOperationException(
            $"Failed to {operationDescription} ({failures.Count} failure(s)):{Environment.NewLine}{failureLines}");
    }
}

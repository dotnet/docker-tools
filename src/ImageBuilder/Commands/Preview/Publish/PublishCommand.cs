// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal sealed class PublishCommand(
    ImagePublisher imagePublisher,
    ILogger<PublishCommand> logger) : ICommand
{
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

        ImageArtifactDetails stagedArtifacts = LoadAndMergeStagedArtifacts(options.InputDirectoryPath);
        RegistryTarget destination = new(registry: destinationRegistry, repoPrefix: options.RepoPrefix);

        ImageArtifactDetails publishedArtifacts = await imagePublisher.PublishAsync(
            manifest: manifestFile.Manifest,
            stagedArtifacts: stagedArtifacts,
            destination: destination,
            cancellationToken: cancellationToken);

        if (!string.IsNullOrWhiteSpace(options.OutputFilePath))
        {
            FileInfo writtenFile = ImageArtifactDetailsSerializer.Save(publishedArtifacts, options.OutputFilePath);
            logger.LogInformation("Wrote published image artifact details to {OutputPath}", writtenFile.FullName);
        }
    }

    private ImageArtifactDetails LoadAndMergeStagedArtifacts(string inputDirectoryPath)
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
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Oras;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal sealed class ImageIndexCreator(
    DockerCli dockerCli,
    IOrasService orasService,
    ILogger<ImageIndexCreator> logger)
{
    public async Task<string> CreateImageIndexAsync(
        RepositoryLocation repository,
        IReadOnlyList<string> tags,
        IReadOnlyList<string> manifestDigests,
        CancellationToken cancellationToken)
    {
        if (tags.Count == 0)
        {
            throw new ArgumentException("At least one tag is required to create an image index.", nameof(tags));
        }

        logger.LogInformation(
            "Creating image index {Repository} [{Tags}] from {PlatformCount} platform(s)",
            repository,
            string.Join(", ", tags),
            manifestDigests.Count);

        string[] tagReferences = tags.Select(repository.WithTag).ToArray();
        string[] manifestReferences = manifestDigests.Select(repository.WithDigest).ToArray();

        List<string> arguments = ["buildx", "imagetools", "create"];

        foreach (string tagReference in tagReferences)
        {
            arguments.AddRange(["-t", tagReference]);
        }

        arguments.AddRange(manifestReferences);

        DockerCommandResult result = await dockerCli.RunAsync(arguments, cancellationToken: cancellationToken);
        result.EnsureSuccessExitCode();

        Descriptor descriptor = await orasService.GetDescriptorAsync(tagReferences[0], cancellationToken);
        return descriptor.Digest;
    }
}

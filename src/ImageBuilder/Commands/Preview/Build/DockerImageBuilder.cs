// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Oras;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed class DockerImageBuilder(IOrasService orasService, DockerCli dockerCli)
{
    // On containerd image stores (such as Docker Desktop), BuildKit attaches a provenance attestation by default,
    // which turns single-platform builds into OCI image indexes. Setting this env var disables default attestations.
    private static readonly Dictionary<string, string> BuildEnvironment = new()
    {
        ["BUILDX_NO_DEFAULT_ATTESTATIONS"] = "1"
    };

    public async Task<string> GetPlatformAsync(CancellationToken cancellationToken)
    {
        // Expected output: "<os>/<arch>", e.g. "linux/amd64", "linux/arm64", or "windows/amd64" (no variant).
        DockerCommandResult result = await dockerCli.RunAsync(
            ["version", "--format", "{{.Server.Os}}/{{.Server.Arch}}"],
            logLevel: LogLevel.Debug,
            cancellationToken: cancellationToken);

        string platform = result.EnsureSuccessExitCode().ProcessOutput.StandardOutput.Trim();
        if (string.IsNullOrEmpty(platform))
        {
            throw new InvalidOperationException("Failed to determine local Docker platform.");
        }

        return platform;
    }

    public async Task<ImageManifest> BuildAsync(
        BuildStep step,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        CancellationToken cancellationToken)
    {
        List<string> arguments = ["build", "--platform", step.Platform];

        if (noCache)
        {
            arguments.Add("--no-cache");
        }

        foreach (ImageReference imageReference in step.ImageReferences)
        {
            arguments.AddRange(["-t", imageReference.ToString()]);
        }

        arguments.AddRange(["-f", step.DockerfilePath]);

        foreach ((string key, string value) in step.BuildArgs)
        {
            arguments.AddRange(["--build-arg", $"{key}={value}"]);
        }

        arguments.AddRange(dockerBuildOptions);
        arguments.Add(step.BuildContextPath);

        DockerCommandResult result = await dockerCli.RunAsync(
            arguments,
            environment: BuildEnvironment,
            cancellationToken: cancellationToken);
        result.EnsureSuccessExitCode();

        return new ImageManifest
        {
            Repository = step.Repository,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };
    }

    public async Task<ImageManifest> PushAsync(
        BuildStep step,
        RegistryTarget pushTarget,
        CancellationToken cancellationToken)
    {
        string destinationRepository = $"{pushTarget.RepoPrefix}{step.Repository}";

        foreach (ImageReference sourceReference in step.ImageReferences)
        {
            await TagAndPushAsync(
                source: sourceReference,
                destination: GetDestination(sourceReference),
                cancellationToken);
        }

        string representativeTag = GetDestination(step.ImageReferences[0]).ToString();
        Descriptor descriptor = await orasService.GetDescriptorAsync(representativeTag, cancellationToken);

        return new ImageManifest
        {
            Registry = pushTarget.Registry,
            Repository = destinationRepository,
            Digest = descriptor.Digest,
            Tags = step.ImageReferences.Select(reference => reference.Tag).ToArray()
        };

        ImageReference GetDestination(ImageReference source) => source with
        {
            Registry = pushTarget.Registry,
            Repository = destinationRepository
        };
    }

    private async Task TagAndPushAsync(
        ImageReference source,
        ImageReference destination,
        CancellationToken cancellationToken)
    {
        string destinationReferenceText = destination.ToString();

        if (destination != source)
        {
            DockerCommandResult tagResult = await dockerCli.RunAsync(
                ["tag", source.ToString(), destinationReferenceText],
                cancellationToken: cancellationToken);

            tagResult.EnsureSuccessExitCode();
        }

        DockerCommandResult pushResult =
            await dockerCli.RunAsync(["push", destinationReferenceText], cancellationToken: cancellationToken);

        pushResult.EnsureSuccessExitCode();
    }
}

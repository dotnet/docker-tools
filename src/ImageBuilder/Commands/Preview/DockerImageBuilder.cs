// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Azure;
using Azure.Identity;
using Microsoft.DotNet.DockerTools.Common;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Oras;
using OrasProject.Oras.Oci;
using OrasProject.Oras.Registry.Remote.Exceptions;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed record DockerCommandFailure(string Arguments, ProcessTextOutput Output);

public sealed record DockerPlatformUnavailable;

public sealed record DigestLookupFailure(string Reference, string Reason);

public sealed record DigestMismatch(PlatformKey Key, IReadOnlyList<string> Digests);

public readonly union DockerCommandError(ProcessFailedToStart, DockerCommandFailure)
{
    public string Format() => this switch
    {
        ProcessFailedToStart { Reason: { Length: > 0 } reason } e =>
            $"Failed to start '{e.FileName} {e.Arguments}': {reason}",

        ProcessFailedToStart e =>
            $"Failed to start '{e.FileName} {e.Arguments}'.",

        DockerCommandFailure e =>
            $"Command 'docker {e.Arguments}' exited with exit code {e.Output.ExitStatus.ExitCode}.",
    };
}

public readonly union GetPlatformError(DockerCommandError, DockerPlatformUnavailable);

public readonly union PushTagError(DockerCommandError, DigestLookupFailure);

public readonly union PushError(PushTagError, DigestMismatch);

public sealed class DockerImageBuilder(
    IOrasService orasService,
    IProcessRunner processRunner,
    ILogger<DockerImageBuilder> logger)
{
    // On containerd image stores (such as Docker Desktop), BuildKit attaches a provenance attestation
    // by default, turning single-platform builds into OCI image indexes rather than image manifests.
    // Setting this env var disables default attestations while being ignored by legacy/Windows builders
    // (which reject --provenance=false as an unknown flag).
    private static readonly Dictionary<string, string> BuildEnvironment = new()
    {
        ["BUILDX_NO_DEFAULT_ATTESTATIONS"] = "1"
    };

    public Task<Result<string, GetPlatformError>> GetPlatformAsync(CancellationToken cancellationToken) =>
        // Expected output: "<os>/<arch>", e.g. "linux/amd64", "linux/arm64", or "windows/amd64" (no variant).
        RunDockerAsync(
            arguments: ["version", "--format", "{{.Server.Os}}/{{.Server.Arch}}"],
            environment: [],
            cancellationToken,
            LogLevel.Debug)
        .MapError(error => (GetPlatformError)error)
        .Bind(output =>
            ParsePlatform(output)
            .MapError(error => (GetPlatformError)error));

    private static Result<string, DockerPlatformUnavailable> ParsePlatform(ProcessTextOutput output)
    {
        string platform = output.StandardOutput.Trim();
        return string.IsNullOrEmpty(platform)
            ? new DockerPlatformUnavailable()
            : platform;
    }

    public Task<Result<ImageManifest, DockerCommandError>> BuildAsync(
        BuildStep step,
        bool noCache,
        IReadOnlyList<string> dockerBuildOptions,
        CancellationToken cancellationToken)
    {
        List<string> arguments = ["build", "--platform", step.Platform, "--progress=plain"];

        if (noCache)
        {
            arguments.Add("--no-cache");
        }

        foreach (ImageReference reference in step.Tags)
        {
            string tag = reference.ToString();
            arguments.Add("-t");
            arguments.Add(tag);
        }

        arguments.Add("-f");
        arguments.Add(step.DockerfilePath);

        foreach ((string key, string value) in step.BuildArgs)
        {
            arguments.Add("--build-arg");
            arguments.Add($"{key}={value}");
        }

        arguments.AddRange(dockerBuildOptions);

        arguments.Add(step.BuildContextPath);

        return RunDockerAsync(arguments, BuildEnvironment, cancellationToken)
            .Map(_ => new ImageManifest
            {
                Repository = step.Repository,
                Tags = step.Tags.Select(tag => tag.Tag).ToArray()
            });
    }

    public Task<Result<Unit, DockerCommandError>> LoginAsync(
        string registry,
        RegistryCredentials credentials,
        CancellationToken cancellationToken) =>
            RunDockerAsync(
                arguments: ["login", "-u", credentials.Username, "--password-stdin", registry],
                environment: [],
                cancellationToken,
                standardInput: $"{credentials.Password}\n")
            .Map(_ => Unit.Value);

    public Task<Result<Unit, DockerCommandError>> LogoutAsync(string registry, CancellationToken cancellationToken) =>
        RunDockerAsync(arguments: ["logout", registry], environment: [], cancellationToken).Map(_ => Unit.Value);

    public Task<Result<ImageManifest, PushError>> PushAsync(
        BuildStep step,
        string pushRegistry,
        string repoPrefix,
        CancellationToken cancellationToken)
    {
        string pushedRepository = $"{repoPrefix}{step.Repository}";

        return step.Tags
            .TraverseAsync(source => PushTagAsync(source, pushRegistry, pushedRepository, cancellationToken))
            .MapError(error => (PushError)error)
            .Bind(digests => ResolveSingleDigest(step.Key, digests).MapError(error => (PushError)error))
            .Map(digest => new ImageManifest
            {
                Registry = pushRegistry,
                Repository = pushedRepository,
                Digest = digest,
                Tags = step.Tags.Select(tag => tag.Tag).ToArray()
            });
    }

    private Task<Result<string, PushTagError>> PushTagAsync(
        ImageReference source,
        string pushRegistry,
        string pushedRepository,
        CancellationToken cancellationToken)
    {
        ImageReference destination = source with
        {
            Registry = pushRegistry,
            Repository = pushedRepository
        };

        string sourceRef = source.ToString();
        string destinationRef = destination.ToString();

        Task<Result<ProcessTextOutput, DockerCommandError>> pushResult = destination != source
            ? RunDockerAsync(["tag", sourceRef, destinationRef], environment: [], cancellationToken)
                .BindAsync(_ => RunDockerAsync(["push", destinationRef], environment: [], cancellationToken))
            : RunDockerAsync(["push", destinationRef], environment: [], cancellationToken);

        return pushResult
            .MapError(error => (PushTagError)error)
            .BindAsync(_ =>
                GetDigestAsync(destinationRef, cancellationToken)
                .MapError(error => (PushTagError)error));
    }

    private async Task<Result<string, DigestLookupFailure>> GetDigestAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            Descriptor descriptor = await orasService.GetDescriptorAsync(reference, cancellationToken);
            return descriptor.Digest;
        }
        catch (Exception ex) when (
            ex is ResponseException
            or HttpRequestException
            or RequestFailedException
            or AuthenticationFailedException)
        {
            return new DigestLookupFailure(reference, ex.Message);
        }
    }

    private static Result<string, DigestMismatch> ResolveSingleDigest(PlatformKey key, IReadOnlyList<string> digests)
    {
        string[] distinctDigests = digests.Distinct(StringComparer.Ordinal).ToArray();
        return distinctDigests.Length == 1
            ? distinctDigests[0]
            : new DigestMismatch(key, distinctDigests);
    }

    private Task<Result<ProcessTextOutput, DockerCommandError>> RunDockerAsync(
        IEnumerable<string> arguments,
        Dictionary<string, string> environment,
        CancellationToken cancellationToken,
        LogLevel logLevel = LogLevel.Information,
        string? standardInput = null)
    {
        string[] args = [.. arguments];
        string argumentsText = string.Join(' ', args);
        string environmentText = $"[{string.Join(", ", environment.Select(pair => $"{pair.Key}={pair.Value}"))}]";

        logger.Log(logLevel, "Running: docker {Arguments} (env: {Environment})", argumentsText, environmentText);

        return processRunner
            .RunAsync(
                fileName: "docker",
                arguments: args,
                environment: environment,
                standardInput: standardInput,
                onOutputLine: line => Console.WriteLine(line.Content),
                cancellationToken: cancellationToken)
            .MapError(error => (DockerCommandError)error)
            .Bind(output => output.ExitStatus.ExitCode switch
            {
                0 => (Result<ProcessTextOutput, DockerCommandError>)output,
                _ => (DockerCommandError)new DockerCommandFailure(argumentsText, output),
            });
    }
}

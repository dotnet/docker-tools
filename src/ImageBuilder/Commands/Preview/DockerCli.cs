// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.DockerTools.Common;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal sealed class DockerCli(IProcessRunner processRunner, ILogger<DockerCli> logger)
{
    private static readonly Dictionary<string, string> DefaultEnvironment = new()
    {
        ["BUILDKIT_PROGRESS"] = "plain"
    };

    public async Task LoginAsync(
        string registry,
        RegistryCredentials credentials,
        CancellationToken cancellationToken)
    {
        DockerCommandResult result = await RunAsync(
            arguments: ["login", "-u", credentials.Username, "--password-stdin", registry],
            environment: [],
            logLevel: LogLevel.Information,
            standardInput: $"{credentials.Password}\n",
            cancellationToken: cancellationToken);

        result.EnsureSuccessExitCode();
    }

    public async Task LogoutAsync(string registry, CancellationToken cancellationToken)
    {
        DockerCommandResult result = await RunAsync(["logout", registry], cancellationToken);
        result.EnsureSuccessExitCode();
    }

    public Task<DockerCommandResult> RunAsync(
        IEnumerable<string> arguments,
        CancellationToken cancellationToken) =>
        RunAsync(
            arguments: arguments,
            environment: [],
            logLevel: LogLevel.Information,
            standardInput: null,
            cancellationToken: cancellationToken);

    public Task<DockerCommandResult> RunAsync(
        IEnumerable<string> arguments,
        LogLevel logLevel,
        CancellationToken cancellationToken) =>
        RunAsync(
            arguments: arguments,
            environment: [],
            logLevel: logLevel,
            standardInput: null,
            cancellationToken: cancellationToken);

    public Task<DockerCommandResult> RunAsync(
        IEnumerable<string> arguments,
        Dictionary<string, string> environment,
        CancellationToken cancellationToken) =>
        RunAsync(
            arguments: arguments,
            environment: environment,
            logLevel: LogLevel.Information,
            standardInput: null,
            cancellationToken: cancellationToken);

    public Task<DockerCommandResult> RunAsync(
        IEnumerable<string> arguments,
        Dictionary<string, string> environment,
        LogLevel logLevel,
        CancellationToken cancellationToken) =>
        RunAsync(
            arguments: arguments,
            environment: environment,
            logLevel: logLevel,
            standardInput: null,
            cancellationToken: cancellationToken);

    private async Task<DockerCommandResult> RunAsync(
        IEnumerable<string> arguments,
        Dictionary<string, string> environment,
        LogLevel logLevel,
        string? standardInput,
        CancellationToken cancellationToken)
    {
        string[] args = arguments.ToArray();
        Dictionary<string, string> effectiveEnvironment = DefaultEnvironment.WithOverrides(environment);

        string argumentsText = string.Join(' ', args);
        string environmentText = $"[{string.Join(", ", effectiveEnvironment.Select(pair => $"{pair.Key}={pair.Value}"))}]";

        logger.Log(logLevel, "Running: docker {Arguments} (env: {Environment})", argumentsText, environmentText);

        Result<ProcessTextOutput, ProcessFailedToStart> runResult = await processRunner.RunAsync(
            fileName: "docker",
            arguments: args,
            environment: effectiveEnvironment,
            standardInput: standardInput,
            onOutputLine: line => Console.WriteLine(line.Content),
            cancellationToken: cancellationToken);

        return runResult switch
        {
            ProcessTextOutput processOutput => new DockerCommandResult(args, processOutput),
            ProcessFailedToStart failed => throw new DockerCommandException(failed),
        };
    }
}

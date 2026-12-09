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
            standardInput: $"{credentials.Password}\n",
            cancellationToken: cancellationToken);

        result.EnsureSuccessExitCode();
    }

    public async Task LogoutAsync(string registry, CancellationToken cancellationToken)
    {
        DockerCommandResult result = await RunAsync(["logout", registry], cancellationToken: cancellationToken);
        result.EnsureSuccessExitCode();
    }

    public async Task<DockerCommandResult> RunAsync(
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        LogLevel logLevel = LogLevel.Information,
        string? standardInput = null,
        CancellationToken cancellationToken = default)
    {
        string[] args = arguments.ToArray();
        Dictionary<string, string> effectiveEnvironment =
            environment is null ? DefaultEnvironment : DefaultEnvironment.WithOverrides(environment);

        string argumentsText = string.Join(' ', args);
        string environmentText = $"[{string.Join(", ", effectiveEnvironment.Select(pair => $"{pair.Key}={pair.Value}"))}]";

        logger.Log(logLevel, "Running: docker {Arguments} (env: {Environment})", argumentsText, environmentText);

        ProcessTextOutput processOutput = await processRunner.RunAsync(
            fileName: "docker",
            arguments: args,
            environment: effectiveEnvironment,
            standardInput: standardInput,
            onOutputLine: line => Console.WriteLine(line.Content),
            cancellationToken: cancellationToken);

        return new DockerCommandResult(args, processOutput);
    }
}

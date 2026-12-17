// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.DotNet.DockerTools.Common;
using Microsoft.DotNet.ImageBuilder.Commands.Preview;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;

namespace Microsoft.DotNet.ImageBuilder.Tests;

[TestClass]
public sealed class DockerCliTests
{
    [TestMethod]
    public async Task PushAsync_TransientLoginFailure_RetriesLoginOnSubsequentCall()
    {
        int loginAttempts = 0;
        List<string[]> executedCommands = [];

        Mock<IProcessRunner> processRunnerMock = new();
        processRunnerMock
            .Setup(runner => runner.RunAsync(
                "docker",
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string?>(),
                It.IsAny<Action<ProcessOutputLine>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((
                string _,
                IEnumerable<string> arguments,
                string? _,
                IReadOnlyDictionary<string, string>? _,
                string? _,
                Action<ProcessOutputLine>? _,
                CancellationToken _) =>
            {
                string[] args = arguments.ToArray();
                executedCommands.Add(args);

                if (args[0] == "login")
                {
                    loginAttempts++;
                    int exitCode = loginAttempts == 1 ? 1 : 0;
                    return new ProcessTextOutput(
                        new ProcessExitStatus(exitCode, canceled: false, signal: null),
                        standardOutput: string.Empty,
                        standardError: string.Empty,
                        processId: 1);
                }

                return new ProcessTextOutput(
                    new ProcessExitStatus(0, canceled: false, signal: null),
                    standardOutput: string.Empty,
                    standardError: string.Empty,
                    processId: 1);
            });

        Mock<IRegistryCredentialsProvider> credentialsProviderMock = new();
        credentialsProviderMock
            .Setup(provider => provider.GetCredentialsAsync(
                "staging.azurecr.io",
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegistryCredentials(Username: "user", Password: "pass"));

        await using DockerCli dockerCli = new(
            processRunnerMock.Object,
            credentialsProviderMock.Object,
            NullLogger<DockerCli>.Instance);

        await Should.ThrowAsync<DockerCommandException>(() =>
            dockerCli.PushAsync("staging.azurecr.io/example/base:1.0", CancellationToken.None));

        await dockerCli.PushAsync("staging.azurecr.io/example/base:1.0", CancellationToken.None);

        loginAttempts.ShouldBe(2);
        executedCommands.ShouldContain(args => args[0] == "push" && args[1] == "staging.azurecr.io/example/base:1.0");
    }

    [TestMethod]
    public async Task CreateImageIndexAsync_EmptyTagReferences_ThrowsArgumentExceptionWithoutRunningDocker()
    {
        Mock<IProcessRunner> processRunnerMock = new();
        Mock<IRegistryCredentialsProvider> credentialsProviderMock = new();

        await using DockerCli dockerCli = new(
            processRunnerMock.Object,
            credentialsProviderMock.Object,
            NullLogger<DockerCli>.Instance);

        await Should.ThrowAsync<ArgumentException>(() =>
            dockerCli.CreateImageIndexAsync(
                tagReferences: [],
                manifestReferences: ["staging.azurecr.io/example/base@sha256:abc123"],
                cancellationToken: CancellationToken.None));

        processRunnerMock.Verify(
            runner => runner.RunAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string?>(),
                It.IsAny<Action<ProcessOutputLine>?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestMethod]
    public async Task DisposeAsync_CalledTwice_IsIdempotent()
    {
        Mock<IProcessRunner> processRunnerMock = new();
        Mock<IRegistryCredentialsProvider> credentialsProviderMock = new();

        DockerCli dockerCli = new(
            processRunnerMock.Object,
            credentialsProviderMock.Object,
            NullLogger<DockerCli>.Instance);

        await dockerCli.DisposeAsync();
        await dockerCli.DisposeAsync();
        dockerCli.Dispose();
    }
}

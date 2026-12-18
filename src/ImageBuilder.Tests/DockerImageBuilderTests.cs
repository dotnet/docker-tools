// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Azure.ResourceManager.ContainerRegistry.Models;
using Microsoft.DotNet.DockerTools.Common;
using Microsoft.DotNet.ImageBuilder.Commands.Preview;
using Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;
using Microsoft.DotNet.ImageBuilder.Configuration;
using Microsoft.DotNet.ImageBuilder.Models;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;
using Microsoft.DotNet.ImageBuilder.Oras;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OrasProject.Oras.Oci;
using Shouldly;

namespace Microsoft.DotNet.ImageBuilder.Tests;

[TestClass]
public sealed class DockerImageBuilderTests
{
    [TestMethod]
    public async Task BuildAsync_PushWithHardcodedFrom_UsesBuiltParentInsteadOfStaleCanonical()
    {
        using TempManifestWorkspace workspace = TempManifestWorkspace.Create(
            baseDockerfile: "FROM docker.io/library/alpine:3.25\n",
            runtimeDockerfile: "FROM mcr.microsoft.com/example/base:1.0-amd64\n");

        List<string[]> dockerCommands = [];
        Dictionary<string, string> attachedAnnotationsBySubject = [];

        DockerImageBuilder builder = CreateBuilder(
            dockerCommands: dockerCommands,
            descriptorsByReference: new Dictionary<string, string>
            {
                ["docker.io/library/alpine:3.25"] = "sha256:alpine111",
                ["staging.azurecr.io/build/1/example/base:1.0-amd64"] = "sha256:freshbase222",
                ["staging.azurecr.io/build/1/example/runtime:1.0-amd64"] = "sha256:freshrunt333",
            },
            attachedAnnotationsBySubject: attachedAnnotationsBySubject,
            copyImageServiceMock: new Mock<ICopyImageService>());

        DependencyGraph graph = workspace.ManifestFile.Manifest.CreateDependencyGraph();
        PlatformKey[] keys =
        [
            new PlatformKey(Repo: "base", Image: "1.0", Platform: "amd64"),
            new PlatformKey(Repo: "runtime", Image: "1.0", Platform: "amd64"),
        ];
        RegistryTarget pushTarget = new(registry: "staging.azurecr.io", repoPrefix: "build/1/");

        await builder.BuildAsync(
            manifestFile: workspace.ManifestFile,
            dependencyGraph: graph,
            orderedPlatformKeys: keys,
            buildPlatform: "linux/amd64",
            buildArgOverrides: new Dictionary<string, string>(),
            noCache: false,
            dockerBuildOptions: [],
            pushTarget: pushTarget,
            cancellationToken: CancellationToken.None);

        dockerCommands.Any(args =>
            args[0] == "tag"
            && args[1] == "staging.azurecr.io/build/1/example/base:1.0-amd64"
            && args[2] == "mcr.microsoft.com/example/base:1.0-amd64").ShouldBeTrue();

        attachedAnnotationsBySubject["staging.azurecr.io/build/1/example/runtime@sha256:freshrunt333"]
            .ShouldContain("\"mcr.microsoft.com/example/base:1.0-amd64\":\"sha256:freshbase222\"");
    }

    [TestMethod]
    public async Task BuildAsync_PushWithMirrorRegistry_MirrorsExternalOutsideManifestRegistryAndPullsDirectForManifestRegistry()
    {
        using TempManifestWorkspace workspace = TempManifestWorkspace.Create(
            baseDockerfile: """
                ARG ALPINE_VERSION=3.25
                FROM alpine:${ALPINE_VERSION}
                """,
            runtimeDockerfile: """
                FROM mcr.microsoft.com/azurelinux/base/core:3.0 AS tools
                FROM mcr.microsoft.com/example/base:1.0-amd64
                COPY --from=tools /etc/os-release /etc/os-release
                """);

        List<string[]> dockerCommands = [];
        Dictionary<string, string> attachedAnnotationsBySubject = [];
        Mock<ICopyImageService> copyImageServiceMock = new();

        PublishConfiguration publishConfig = new()
        {
            RegistryAuthentication =
            [
                new RegistryAuthentication
                {
                    Server = "staging.azurecr.io",
                    Subscription = "00000000-0000-0000-0000-000000000000",
                    ResourceGroup = "test-rg",
                    ServiceConnection = new ServiceConnection { Name = "test-sc" }
                }
            ]
        };

        DockerImageBuilder builder = CreateBuilder(
            dockerCommands: dockerCommands,
            descriptorsByReference: new Dictionary<string, string>
            {
                ["staging.azurecr.io/mirror/library/alpine:3.26"] = "sha256:alpine326",
                ["mcr.microsoft.com/azurelinux/base/core:3.0"] = "sha256:azurelinux30",
                ["staging.azurecr.io/build/1/example/base:1.0-amd64"] = "sha256:freshbase222",
                ["staging.azurecr.io/build/1/example/runtime:1.0-amd64"] = "sha256:freshrunt333",
            },
            attachedAnnotationsBySubject: attachedAnnotationsBySubject,
            copyImageServiceMock: copyImageServiceMock,
            publishConfig: publishConfig);

        DependencyGraph graph = workspace.ManifestFile.Manifest.CreateDependencyGraph();
        PlatformKey[] keys =
        [
            new PlatformKey(Repo: "base", Image: "1.0", Platform: "amd64"),
            new PlatformKey(Repo: "runtime", Image: "1.0", Platform: "amd64"),
        ];
        RegistryTarget pushTarget = new(registry: "staging.azurecr.io", repoPrefix: "build/1/");
        MirrorRegistry mirrorRegistry = new("Staging.AzureCR.io/mirror/");

        await builder.BuildAsync(
            manifestFile: workspace.ManifestFile,
            dependencyGraph: graph,
            orderedPlatformKeys: keys,
            buildPlatform: "linux/amd64",
            buildArgOverrides: new Dictionary<string, string> { ["ALPINE_VERSION"] = "3.26" },
            noCache: false,
            dockerBuildOptions: [],
            pushTarget: pushTarget,
            mirrorRegistry: mirrorRegistry,
            cancellationToken: CancellationToken.None);

        // External image outside manifest.registry (alpine:3.26) is imported into mirror, pulled by digest, and tagged canonically.
        copyImageServiceMock.Verify(
            service => service.ImportImageAsync(
                It.Is<string[]>(tags => tags.SequenceEqual(new[] { "mirror/library/alpine:3.26" })),
                "staging.azurecr.io",
                "library/alpine:3.26",
                false,
                It.IsAny<CancellationToken>(),
                "docker.io",
                null,
                false),
            Times.Once);

        // External image inside manifest.registry (mcr.microsoft.com/azurelinux/base/core:3.0) is NOT mirrored.
        copyImageServiceMock.Verify(
            service => service.ImportImageAsync(
                It.IsAny<string[]>(),
                It.IsAny<string>(),
                It.Is<string>(src => src.Contains("azurelinux", StringComparison.Ordinal)),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<string?>(),
                It.IsAny<ContainerRegistryImportSourceCredentials?>(),
                It.IsAny<bool>()),
            Times.Never);

        dockerCommands.Any(args =>
            args[0] == "pull"
            && args.Contains("staging.azurecr.io/mirror/library/alpine@sha256:alpine326")).ShouldBeTrue();

        dockerCommands.Any(args =>
            args[0] == "tag"
            && args[1] == "staging.azurecr.io/mirror/library/alpine@sha256:alpine326"
            && args[2] == "docker.io/library/alpine:3.26").ShouldBeTrue();

        dockerCommands.Any(args =>
            args[0] == "pull"
            && args.Contains("mcr.microsoft.com/azurelinux/base/core@sha256:azurelinux30")).ShouldBeTrue();

        dockerCommands.Any(args =>
            args[0] == "tag"
            && args[1] == "staging.azurecr.io/build/1/example/base:1.0-amd64"
            && args[2] == "mcr.microsoft.com/example/base:1.0-amd64").ShouldBeTrue();

        attachedAnnotationsBySubject["staging.azurecr.io/build/1/example/base@sha256:freshbase222"]
            .ShouldContain("\"docker.io/library/alpine:3.26\":\"sha256:alpine326\"");

        attachedAnnotationsBySubject["staging.azurecr.io/build/1/example/runtime@sha256:freshrunt333"]
            .ShouldContain("\"mcr.microsoft.com/example/base:1.0-amd64\":\"sha256:freshbase222\"");

        attachedAnnotationsBySubject["staging.azurecr.io/build/1/example/runtime@sha256:freshrunt333"]
            .ShouldContain("\"mcr.microsoft.com/azurelinux/base/core:3.0\":\"sha256:azurelinux30\"");
    }

    [TestMethod]
    public async Task BuildAsync_MirrorRegistryWithDigestPinnedExternalBase_ThrowsValidationErrorBeforeRunningDocker()
    {
        using TempManifestWorkspace workspace = TempManifestWorkspace.Create(
            baseDockerfile: "FROM alpine@sha256:1111111111111111111111111111111111111111111111111111111111111111\n",
            runtimeDockerfile: "FROM mcr.microsoft.com/example/base:1.0-amd64\n");

        List<string[]> dockerCommands = [];

        DockerImageBuilder builder = CreateBuilder(
            dockerCommands: dockerCommands,
            descriptorsByReference: [],
            attachedAnnotationsBySubject: [],
            copyImageServiceMock: new Mock<ICopyImageService>());

        DependencyGraph graph = workspace.ManifestFile.Manifest.CreateDependencyGraph();
        PlatformKey[] keys = [new PlatformKey(Repo: "base", Image: "1.0", Platform: "amd64")];

        ImageBuilderConfigurationException exception = await Should.ThrowAsync<ImageBuilderConfigurationException>(() =>
            builder.BuildAsync(
                manifestFile: workspace.ManifestFile,
                dependencyGraph: graph,
                orderedPlatformKeys: keys,
                buildPlatform: "linux/amd64",
                buildArgOverrides: new Dictionary<string, string>(),
                noCache: false,
                dockerBuildOptions: [],
                pushTarget: null,
                mirrorRegistry: new MirrorRegistry("staging.azurecr.io/mirror/"),
                cancellationToken: CancellationToken.None));

        exception.Message.ShouldContain("Digest-pinned base image");
        dockerCommands.Any(args => args[0] == "build").ShouldBeFalse();
    }

    [TestMethod]
    public async Task BuildAsync_SameTaggedBaseUsedForMultiplePlatformsInOneDockerfile_ThrowsValidationError()
    {
        using TempManifestWorkspace workspace = TempManifestWorkspace.Create(
            baseDockerfile: """
                FROM --platform=linux/arm64 alpine:3.25 AS builder
                FROM alpine:3.25
                """,
            runtimeDockerfile: "FROM mcr.microsoft.com/example/base:1.0-amd64\n");

        List<string[]> dockerCommands = [];

        DockerImageBuilder builder = CreateBuilder(
            dockerCommands: dockerCommands,
            descriptorsByReference: [],
            attachedAnnotationsBySubject: [],
            copyImageServiceMock: new Mock<ICopyImageService>());

        DependencyGraph graph = workspace.ManifestFile.Manifest.CreateDependencyGraph();
        PlatformKey[] keys = [new PlatformKey(Repo: "base", Image: "1.0", Platform: "amd64")];

        ImageBuilderConfigurationException exception = await Should.ThrowAsync<ImageBuilderConfigurationException>(() =>
            builder.BuildAsync(
                manifestFile: workspace.ManifestFile,
                dependencyGraph: graph,
                orderedPlatformKeys: keys,
                buildPlatform: "linux/amd64",
                buildArgOverrides: new Dictionary<string, string>(),
                noCache: false,
                dockerBuildOptions: [],
                pushTarget: new RegistryTarget(registry: "staging.azurecr.io", repoPrefix: "build/1/"),
                cancellationToken: CancellationToken.None));

        exception.Message.ShouldContain("referenced for multiple platforms");
        dockerCommands.Any(args => args[0] == "build").ShouldBeFalse();
    }

    [TestMethod]
    public void MirrorRegistry_NormalizesPrefixAndCanonicalReferences()
    {
        MirrorRegistry mirrorRegistry = new("MyACR.azurecr.io/Mirror/");
        mirrorRegistry.Prefix.ShouldBe("myacr.azurecr.io/mirror/");

        mirrorRegistry.TryGetMirroredReference(
            canonicalReference: "alpine:3.25",
            manifestRegistry: "mcr.microsoft.com",
            out string? shorthandMirrored).ShouldBeTrue();
        shorthandMirrored.ShouldBe("myacr.azurecr.io/mirror/library/alpine:3.25");

        mirrorRegistry.TryGetMirroredReference(
            canonicalReference: "index.docker.io/library/alpine:3.25",
            manifestRegistry: "mcr.microsoft.com",
            out string? indexMirrored).ShouldBeTrue();
        indexMirrored.ShouldBe("myacr.azurecr.io/mirror/library/alpine:3.25");

        mirrorRegistry.TryGetMirroredReference(
            canonicalReference: "DOCKER.IO/library/alpine:3.25",
            manifestRegistry: "mcr.microsoft.com",
            out string? uppercaseMirrored).ShouldBeTrue();
        uppercaseMirrored.ShouldBe("myacr.azurecr.io/mirror/library/alpine:3.25");

        mirrorRegistry.TryGetMirroredReference(
            canonicalReference: "ubuntu.azurecr.io/ubuntu:24.04",
            manifestRegistry: "mcr.microsoft.com",
            out string? thirdPartyMirrored).ShouldBeTrue();
        thirdPartyMirrored.ShouldBe("myacr.azurecr.io/mirror/ubuntu.azurecr.io/ubuntu:24.04");

        mirrorRegistry.TryGetMirroredReference(
            canonicalReference: "mcr.microsoft.com/windows/servercore:ltsc2025",
            manifestRegistry: "mcr.microsoft.com",
            out _).ShouldBeFalse();

        Should.Throw<ArgumentException>(() => new MirrorRegistry("/"));
    }

    [TestMethod]
    public async Task BuildAsync_IncompleteRegistryAuth_DoesNotInvokeAcrImport()
    {
        using TempManifestWorkspace workspace = TempManifestWorkspace.Create(
            baseDockerfile: "FROM alpine:3.25\n",
            runtimeDockerfile: "FROM mcr.microsoft.com/example/base:1.0-amd64\n");

        List<string[]> dockerCommands = [];
        Mock<ICopyImageService> copyImageServiceMock = new();

        PublishConfiguration publishConfig = new()
        {
            RegistryAuthentication =
            [
                new RegistryAuthentication { Server = "staging.azurecr.io" }
            ]
        };

        DockerImageBuilder builder = CreateBuilder(
            dockerCommands: dockerCommands,
            descriptorsByReference: new Dictionary<string, string>
            {
                ["staging.azurecr.io/mirror/library/alpine:3.25"] = "sha256:alpine325",
                ["staging.azurecr.io/build/1/example/base:1.0-amd64"] = "sha256:freshbase222",
            },
            attachedAnnotationsBySubject: [],
            copyImageServiceMock: copyImageServiceMock,
            publishConfig: publishConfig);

        DependencyGraph graph = workspace.ManifestFile.Manifest.CreateDependencyGraph();
        PlatformKey[] keys = [new PlatformKey(Repo: "base", Image: "1.0", Platform: "amd64")];

        await builder.BuildAsync(
            manifestFile: workspace.ManifestFile,
            dependencyGraph: graph,
            orderedPlatformKeys: keys,
            buildPlatform: "linux/amd64",
            buildArgOverrides: new Dictionary<string, string>(),
            noCache: false,
            dockerBuildOptions: [],
            pushTarget: new RegistryTarget(registry: "staging.azurecr.io", repoPrefix: "build/1/"),
            mirrorRegistry: new MirrorRegistry("staging.azurecr.io/mirror/"),
            cancellationToken: CancellationToken.None);

        copyImageServiceMock.Verify(
            service => service.ImportImageAsync(
                It.IsAny<string[]>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<string?>(),
                It.IsAny<ContainerRegistryImportSourceCredentials?>(),
                It.IsAny<bool>()),
            Times.Never);
    }

    [TestMethod]
    public async Task BuildAsync_PartialBuildWithUnbuiltParent_FetchesFromStagingOrFallsBackToCanonical()
    {
        using TempManifestWorkspace workspace = TempManifestWorkspace.Create(
            baseDockerfile: "FROM alpine:3.25\n",
            runtimeDockerfile: "FROM mcr.microsoft.com/example/base:1.0-amd64\n");

        List<string[]> dockerCommands = [];
        Dictionary<string, string> attachedAnnotationsBySubject = [];

        DockerImageBuilder builder = CreateBuilder(
            dockerCommands: dockerCommands,
            descriptorsByReference: new Dictionary<string, string>
            {
                ["staging.azurecr.io/build/1/example/base:1.0-amd64"] = "sha256:stagedbase111",
                ["staging.azurecr.io/build/1/example/runtime:1.0-amd64"] = "sha256:freshrunt333",
            },
            attachedAnnotationsBySubject: attachedAnnotationsBySubject,
            copyImageServiceMock: new Mock<ICopyImageService>());

        DependencyGraph graph = workspace.ManifestFile.Manifest.CreateDependencyGraph();
        PlatformKey[] keys = [new PlatformKey(Repo: "runtime", Image: "1.0", Platform: "amd64")];
        RegistryTarget pushTarget = new(registry: "staging.azurecr.io", repoPrefix: "build/1/");

        await builder.BuildAsync(
            manifestFile: workspace.ManifestFile,
            dependencyGraph: graph,
            orderedPlatformKeys: keys,
            buildPlatform: "linux/amd64",
            buildArgOverrides: new Dictionary<string, string>(),
            noCache: false,
            dockerBuildOptions: [],
            pushTarget: pushTarget,
            cancellationToken: CancellationToken.None);

        dockerCommands.Any(args =>
            args[0] == "pull"
            && args.Contains("staging.azurecr.io/build/1/example/base@sha256:stagedbase111")).ShouldBeTrue();

        dockerCommands.Any(args =>
            args[0] == "tag"
            && args[1] == "staging.azurecr.io/build/1/example/base@sha256:stagedbase111"
            && args[2] == "mcr.microsoft.com/example/base:1.0-amd64").ShouldBeTrue();

        attachedAnnotationsBySubject["staging.azurecr.io/build/1/example/runtime@sha256:freshrunt333"]
            .ShouldContain("\"mcr.microsoft.com/example/base:1.0-amd64\":\"sha256:stagedbase111\"");
    }

    [TestMethod]
    public async Task BuildAsync_LocalBuildWithoutPush_TagsWithCanonicalManifestReferences()
    {
        using TempManifestWorkspace workspace = TempManifestWorkspace.Create(
            baseDockerfile: "FROM docker.io/library/alpine:3.25\n",
            runtimeDockerfile: "FROM mcr.microsoft.com/example/base:1.0-amd64\n");

        List<string[]> dockerCommands = [];

        DockerImageBuilder builder = CreateBuilder(
            dockerCommands: dockerCommands,
            descriptorsByReference: [],
            attachedAnnotationsBySubject: [],
            copyImageServiceMock: new Mock<ICopyImageService>());

        DependencyGraph graph = workspace.ManifestFile.Manifest.CreateDependencyGraph();
        PlatformKey[] keys =
        [
            new PlatformKey(Repo: "base", Image: "1.0", Platform: "amd64"),
            new PlatformKey(Repo: "runtime", Image: "1.0", Platform: "amd64"),
        ];

        await builder.BuildAsync(
            manifestFile: workspace.ManifestFile,
            dependencyGraph: graph,
            orderedPlatformKeys: keys,
            buildPlatform: "linux/amd64",
            buildArgOverrides: new Dictionary<string, string>(),
            noCache: false,
            dockerBuildOptions: [],
            pushTarget: null,
            cancellationToken: CancellationToken.None);

        dockerCommands.Any(args =>
            args[0] == "build"
            && args.Contains("mcr.microsoft.com/example/base:1.0-amd64")).ShouldBeTrue();
    }

    private static DockerImageBuilder CreateBuilder(
        List<string[]> dockerCommands,
        Dictionary<string, string> descriptorsByReference,
        Dictionary<string, string> attachedAnnotationsBySubject,
        Mock<ICopyImageService> copyImageServiceMock,
        PublishConfiguration? publishConfig = null)
    {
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
                dockerCommands.Add(args);

                return new ProcessTextOutput(
                    new ProcessExitStatus(0, canceled: false, signal: null),
                    standardOutput: string.Empty,
                    standardError: string.Empty,
                    processId: 1);
            });

        Mock<IRegistryCredentialsProvider> credentialsProviderMock = new();

        Mock<IOrasService> orasServiceMock = new();
        orasServiceMock
            .Setup(oras => oras.GetDescriptorAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string reference, CancellationToken _) =>
            {
                if (!descriptorsByReference.TryGetValue(reference, out string? digest))
                {
                    throw new InvalidOperationException($"Unexpected ORAS descriptor lookup for '{reference}'.");
                }

                return new Descriptor
                {
                    MediaType = "application/vnd.oci.image.manifest.v1+json",
                    Digest = digest,
                };
            });

        orasServiceMock
            .Setup(oras => oras.GetReferrersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync([]);

        orasServiceMock
            .Setup(oras => oras.AttachArtifactAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<IDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((
                string reference,
                string _,
                IDictionary<string, string> annotations,
                CancellationToken _) =>
            {
                attachedAnnotationsBySubject[reference] = annotations[ImageBuilderAnnotations.BaseImages];
                return "sha256:referrer";
            });

        copyImageServiceMock
            .Setup(service => service.ImportImageAsync(
                It.IsAny<string[]>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<string?>(),
                It.IsAny<ContainerRegistryImportSourceCredentials?>(),
                It.IsAny<bool>()))
            .Returns(Task.CompletedTask);

        DockerCli dockerCli = new(
            processRunnerMock.Object,
            credentialsProviderMock.Object,
            NullLogger<DockerCli>.Instance);

        ImageInfoMetadataService metadataService = new(orasServiceMock.Object);

        return new DockerImageBuilder(
            dockerCli: dockerCli,
            orasService: orasServiceMock.Object,
            copyImageService: copyImageServiceMock.Object,
            imageInfoMetadataService: metadataService,
            publishConfigOptions: Options.Create(publishConfig ?? new PublishConfiguration()),
            logger: NullLogger<DockerImageBuilder>.Instance);
    }

    private sealed class TempManifestWorkspace : IDisposable
    {
        private readonly string _directoryPath;

        private TempManifestWorkspace(string directoryPath, ManifestFile manifestFile)
        {
            _directoryPath = directoryPath;
            ManifestFile = manifestFile;
        }

        public ManifestFile ManifestFile { get; }

        public static TempManifestWorkspace Create(string baseDockerfile, string runtimeDockerfile)
        {
            string directoryPath = Path.Combine(Path.GetTempPath(), $"imagebuilder-test-{Guid.NewGuid():N}");
            string baseDirectoryPath = Path.Combine(directoryPath, "base");
            string runtimeDirectoryPath = Path.Combine(directoryPath, "runtime");
            Directory.CreateDirectory(baseDirectoryPath);
            Directory.CreateDirectory(runtimeDirectoryPath);

            File.WriteAllText(Path.Combine(baseDirectoryPath, "Dockerfile"), baseDockerfile);
            File.WriteAllText(Path.Combine(runtimeDirectoryPath, "Dockerfile"), runtimeDockerfile);

            string manifestFilePath = Path.Combine(directoryPath, "manifest.json");
            File.WriteAllText(manifestFilePath, """
                {
                  "registry": "mcr.microsoft.com",
                  "repos": {
                    "base": {
                      "name": "example/base",
                      "images": {
                        "1.0": {
                          "platforms": {
                            "amd64": {
                              "platform": "linux/amd64",
                              "dockerfilePath": "base/Dockerfile",
                              "tags": [ "1.0-amd64" ]
                            }
                          }
                        }
                      }
                    },
                    "runtime": {
                      "name": "example/runtime",
                      "images": {
                        "1.0": {
                          "platforms": {
                            "amd64": {
                              "platform": "linux/amd64",
                              "dockerfilePath": "runtime/Dockerfile",
                              "tags": [ "1.0-amd64" ],
                              "dependsOn": [ "base__1.0__amd64" ]
                            }
                          }
                        }
                      }
                    }
                  }
                }
                """);

            return new TempManifestWorkspace(directoryPath, ManifestSerializer.Load(manifestFilePath));
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_directoryPath, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}

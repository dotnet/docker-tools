// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;
using Shouldly;

namespace Microsoft.DotNet.ImageBuilder.Tests;

[TestClass]
public sealed class DockerfileBaseImageParserTests
{
    [TestMethod]
    public void Parse_BuildArgOverrides_AppliesToBaseImageReference()
    {
        const string dockerfile = """
            ARG ALPINE_VERSION=3.25
            FROM alpine:${ALPINE_VERSION}
            """;

        Dictionary<string, string> buildArgs = new()
        {
            ["ALPINE_VERSION"] = "3.26"
        };

        Result<DockerfileBaseImage[], BaseImageParseError> result = DockerfileBaseImageParser.Parse(
            dockerfileContent: dockerfile,
            targetPlatform: "linux/amd64",
            buildArgs: buildArgs);

        DockerfileBaseImage[] baseImages = result.Value.ShouldBeOfType<DockerfileBaseImage[]>();
        baseImages.ShouldBe([
            new DockerfileBaseImage(
                Reference: "docker.io/library/alpine:3.26",
                Platform: "linux/amd64")
        ]);
    }

    [TestMethod]
    public void Parse_ChainedGlobalArgsInFromPlatform_AppliesBuildArgOverrideInDeclarationOrder()
    {
        const string dockerfile = """
            ARG BASE_PLATFORM=linux/arm64
            ARG EFFECTIVE_PLATFORM=$BASE_PLATFORM
            FROM --platform=$EFFECTIVE_PLATFORM alpine:3.25
            """;

        Dictionary<string, string> buildArgs = new()
        {
            ["BASE_PLATFORM"] = "linux/amd64"
        };

        Result<DockerfileBaseImage[], BaseImageParseError> result = DockerfileBaseImageParser.Parse(
            dockerfileContent: dockerfile,
            targetPlatform: "linux/arm64",
            buildArgs: buildArgs,
            buildPlatform: "linux/amd64");

        DockerfileBaseImage[] baseImages = result.Value.ShouldBeOfType<DockerfileBaseImage[]>();
        baseImages.ShouldBe([
            new DockerfileBaseImage(
                Reference: "docker.io/library/alpine:3.25",
                Platform: "linux/amd64")
        ]);
    }

    [TestMethod]
    public void Parse_UnresolvedOrMalformedFromPlatformVariable_ReturnsParseErrors()
    {
        const string dockerfile = """
            FROM --platform=$UNKNOWN_PLAT alpine:3.25 AS stage1
            FROM --platform=linux/$UNKNOWN_ARCH alpine:3.25 AS stage2
            """;

        Result<DockerfileBaseImage[], BaseImageParseError> result = DockerfileBaseImageParser.Parse(
            dockerfileContent: dockerfile,
            targetPlatform: "linux/arm64",
            buildArgs: new Dictionary<string, string>());

        BaseImageParseError parseError = result.Value.ShouldBeOfType<BaseImageParseError>();
        parseError.Errors.ShouldContain(error => error.Contains("UNKNOWN_PLAT"));
        parseError.Errors.ShouldContain(error => error.Contains("UNKNOWN_ARCH"));
    }

    [TestMethod]
    public void Parse_FromPlatformParameterExpansionModifiers_EvaluatesOnlyTakenBranches()
    {
        const string dockerfile = """
            ARG P=linux/amd64
            ARG VARIANT
            FROM --platform=${P:-$UNSET_FALLBACK} alpine:3.25 AS stage1
            FROM --platform=linux/arm${VARIANT:+/$UNSET_VARIANT} alpine:3.25 AS stage2
            """;

        Result<DockerfileBaseImage[], BaseImageParseError> result = DockerfileBaseImageParser.Parse(
            dockerfileContent: dockerfile,
            targetPlatform: "linux/arm64",
            buildArgs: new Dictionary<string, string>());

        DockerfileBaseImage[] baseImages = result.Value.ShouldBeOfType<DockerfileBaseImage[]>();
        baseImages.ShouldBe([
            new DockerfileBaseImage(Reference: "docker.io/library/alpine:3.25", Platform: "linux/amd64"),
            new DockerfileBaseImage(Reference: "docker.io/library/alpine:3.25", Platform: "linux/arm"),
        ]);
    }
}

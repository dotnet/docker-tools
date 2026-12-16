// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;
using Shouldly;

namespace Microsoft.DotNet.ImageBuilder.Tests;

[TestClass]
public sealed class BuildMetadataParserTests
{
    [TestMethod]
    [DataRow(
        "pkg:docker/mcr.microsoft.com/dotnet/runtime-deps@9.0-noble?platform=linux%2Famd64",
        "mcr.microsoft.com/dotnet/runtime-deps:9.0-noble")]
    [DataRow(
        "pkg:docker/mcr.microsoft.com/dotnet/runtime@9.0#section",
        "mcr.microsoft.com/dotnet/runtime:9.0")]
    [DataRow(
        "pkg:docker/ubuntu@24.04",
        "docker.io/library/ubuntu:24.04")]
    [DataRow(
        "pkg:docker/index.docker.io/library/ubuntu@24.04",
        "docker.io/library/ubuntu:24.04")]
    [DataRow(
        "pkg:docker/myorg/myimage@1.0",
        "docker.io/myorg/myimage:1.0")]
    [DataRow(
        "pkg:docker/mcr.microsoft.com/dotnet/sdk@sha256%3AABC123",
        "mcr.microsoft.com/dotnet/sdk@sha256:abc123")]
    [DataRow(
        "pkg:oci/alpine?digest=sha256%3AABC123",
        "docker.io/library/alpine@sha256:abc123")]
    [DataRow(
        "pkg:docker/alpine",
        "docker.io/library/alpine:latest")]
    [DataRow(
        "PKG:DOCKER/mcr.microsoft.com/dotnet/runtime@9.0",
        "mcr.microsoft.com/dotnet/runtime:9.0")]
    [DataRow(
        "pkg:docker/mcr.microsoft.com/dotnet%2Fruntime@9.0",
        "mcr.microsoft.com/dotnet/runtime:9.0")]
    public void ConvertDockerPurlToReference_ValidImagePurl_ReturnsNormalizedReference(
        string purl,
        string expectedReference)
    {
        string? actualReference = BuildMetadataParser.ConvertDockerPurlToReference(purl);

        actualReference.ShouldBe(expectedReference);
    }

    [TestMethod]
    [DataRow("https://github.com/dotnet/dotnet-docker.git")]
    [DataRow("pkg:nuget/Newtonsoft.Json@13.0.1")]
    [DataRow("pkg:oci/my-repo?ref_type=blob")]
    [DataRow("pkg:oci/my-repo?ref_type=bundle")]
    [DataRow("pkg:docker/")]
    [DataRow("pkg:docker/?platform=linux%2Famd64")]
    public void ConvertDockerPurlToReference_NonImageOrEmptyPurl_ReturnsNull(string purl)
    {
        string? actualReference = BuildMetadataParser.ConvertDockerPurlToReference(purl);

        actualReference.ShouldBeNull();
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Commands.Preview;
using Microsoft.DotNet.ImageBuilder.Oras;
using Moq;
using Shouldly;

namespace Microsoft.DotNet.ImageBuilder.Tests;

[TestClass]
public class ImageInfoMetadataServiceTests
{
    private const string Subject = "myregistry.azurecr.io/example/base@sha256:subject";
    private const string AlpineReference = "docker.io/library/alpine:3.25";
    private const string BaseImagesAnnotation = $$"""{"{{AlpineReference}}":"sha256:alpine-new"}""";

    public TestContext? TestContext { get; set; }

    private CancellationToken CancellationToken => TestContext?.CancellationToken ?? default;

    [TestMethod]
    public async Task AttachAsync_SkipsDuplicateImageInfo()
    {
        Mock<IOrasService> orasServiceMock = CreateOrasServiceMock(
            CreateImageInfoReferrer("existing", created: "2026-01-01T00:00:00Z", BaseImagesAnnotation));
        ImageInfoMetadataService service = new(orasServiceMock.Object);

        await service.AttachAsync(Subject, CreateImageInfo(), CancellationToken);

        orasServiceMock.Verify(VerifiableAttach(), Times.Never());
    }

    [TestMethod]
    public async Task AttachAsync_ComparesOnlyLatestImageInfo()
    {
        const string differentBaseImages = $$"""{"{{AlpineReference}}":"sha256:alpine-old"}""";
        Mock<IOrasService> orasServiceMock = CreateOrasServiceMock(
            CreateImageInfoReferrer("older", created: "2026-01-01T00:00:00Z", BaseImagesAnnotation),
            CreateImageInfoReferrer("latest", created: "2026-02-01T00:00:00Z", differentBaseImages));
        ImageInfoMetadataService service = new(orasServiceMock.Object);

        await service.AttachAsync(Subject, CreateImageInfo(), CancellationToken);

        orasServiceMock.Verify(VerifiableAttach(), Times.Once());
    }

    [TestMethod]
    public async Task AttachAsync_RecordsUpdatedBaseImageDigest()
    {
        // The same image digest can be rebuilt from a newer base image digest, e.g. when only another platform
        // in the base image's index changed. The new digest must be recorded so the image isn't reported stale.
        const string olderBaseImages = $$"""{"{{AlpineReference}}":"sha256:alpine-old"}""";
        Mock<IOrasService> orasServiceMock = CreateOrasServiceMock(
            CreateImageInfoReferrer("latest", created: "2026-01-01T00:00:00Z", olderBaseImages));
        IDictionary<string, string>? attachedAnnotations = null;
        orasServiceMock
            .Setup(VerifiableAttach())
            .Callback((string _, string _, IDictionary<string, string> annotations, CancellationToken _) =>
                attachedAnnotations = annotations)
            .ReturnsAsync("attached");
        ImageInfoMetadataService service = new(orasServiceMock.Object);

        ImageInfoAttachResult result = await service.AttachAsync(Subject, CreateImageInfo(), CancellationToken);

        result.ShouldBe(new ImageInfoAttached("attached"));
        attachedAnnotations.ShouldNotBeNull();
        attachedAnnotations[ImageBuilderAnnotations.BaseImages].ShouldBe(BaseImagesAnnotation);
    }

    private static ImageInfo CreateImageInfo() =>
        new([new BaseImage(Reference: AlpineReference, Digest: "sha256:alpine-new")]);

    private static ReferrerInfo CreateImageInfoReferrer(string digest, string created, string baseImages) =>
        new(digest, OciArtifactType.ImageInfo)
        {
            Annotations = new Dictionary<string, string>
            {
                [OciAnnotations.ImageCreated] = created,
                [ImageBuilderAnnotations.BaseImages] = baseImages,
            }
        };

    private static Mock<IOrasService> CreateOrasServiceMock(params ReferrerInfo[] referrers)
    {
        Mock<IOrasService> orasServiceMock = new();
        orasServiceMock
            .Setup(oras => oras.GetReferrersAsync(Subject, It.IsAny<CancellationToken>(), false))
            .ReturnsAsync(referrers);
        orasServiceMock
            .Setup(VerifiableAttach())
            .ReturnsAsync("attached");
        return orasServiceMock;
    }

    private static Expression<Func<IOrasService, Task<string>>> VerifiableAttach() =>
        oras => oras.AttachArtifactAsync(
            Subject,
            OciArtifactType.ImageInfo,
            It.IsAny<IDictionary<string, string>>(),
            It.IsAny<CancellationToken>());
}

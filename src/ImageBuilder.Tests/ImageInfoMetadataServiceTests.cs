// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Commands.Preview;
using Microsoft.DotNet.ImageBuilder.Oras;
using Moq;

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
    public async Task AttachAsync_LatestImageInfoHasSameBaseImages_DoesNotAttachAgain()
    {
        Mock<IOrasService> orasServiceMock = CreateOrasServiceMock(
            CreateImageInfoReferrer("existing", created: "2026-01-01T00:00:00Z", BaseImagesAnnotation));
        ImageInfoMetadataService service = new(orasServiceMock.Object);

        await service.AttachAsync(Subject, CreateImageInfo(), CancellationToken);

        orasServiceMock.Verify(VerifiableAttach(), Times.Never());
    }

    [TestMethod]
    public async Task AttachAsync_OnlyOlderImageInfoHasSameBaseImages_Attaches()
    {
        const string differentBaseImages = $$"""{"{{AlpineReference}}":"sha256:alpine-old"}""";
        Mock<IOrasService> orasServiceMock = CreateOrasServiceMock(
            CreateImageInfoReferrer("older", created: "2026-01-01T00:00:00Z", BaseImagesAnnotation),
            CreateImageInfoReferrer("latest", created: "2026-02-01T00:00:00Z", differentBaseImages));
        ImageInfoMetadataService service = new(orasServiceMock.Object);

        await service.AttachAsync(Subject, CreateImageInfo(), CancellationToken);

        orasServiceMock.Verify(VerifiableAttach(), Times.Once());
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

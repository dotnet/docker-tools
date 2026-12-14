// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

// BaseImages holds canonical base-image references resolved during the build, or null when
// the builder cannot capture BuildKit provenance (for example, Windows classic builds).
internal sealed record PushedImage(
    ImageManifest Manifest,
    string Digest,
    string DigestReference,
    IReadOnlyList<BaseImage>? BaseImages);

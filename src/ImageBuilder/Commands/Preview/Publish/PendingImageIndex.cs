// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal sealed record PendingImageIndex(
    ImageKey Key,
    RepositoryLocation Staging,
    RepositoryLocation Destination,
    IReadOnlyList<string> ManifestDigests,
    IReadOnlyList<string> Tags);

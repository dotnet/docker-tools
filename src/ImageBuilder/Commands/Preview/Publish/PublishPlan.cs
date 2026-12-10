// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal sealed record PublishPlan(
    IReadOnlyList<StagedImageManifest> StagedImageManifests,
    IReadOnlyList<PendingImageIndex> PendingImageIndexes,
    IReadOnlyList<StagedImageIndex> StagedImageIndexes);

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed record BuildPlan(IReadOnlyList<BuildWave> Waves);

public sealed record BuildWave(IReadOnlyList<BuildStep> Steps);

public sealed record BuildStep(
    PlatformKey Key,
    string Platform,
    string DockerfilePath,
    string BuildContextPath,
    IReadOnlyList<ImageReference> Tags);

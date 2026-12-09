// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal sealed record BuildStep(
    PlatformKey Key,
    string Repository,
    string Platform,
    string DockerfilePath,
    string BuildContextPath,
    IReadOnlyList<ImageReference> ImageReferences,
    IReadOnlyDictionary<string, string> BuildArgs);

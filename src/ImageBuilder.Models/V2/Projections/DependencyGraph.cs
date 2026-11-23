// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

public sealed record DependencyGraph(
    Dictionary<PlatformKey, List<PlatformKey>> Dependencies,
    Dictionary<PlatformKey, List<PlatformKey>> Dependents);

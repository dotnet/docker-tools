// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal readonly union ArtifactKey(PlatformKey, ImageKey)
{
    public string Describe() => this switch
    {
        PlatformKey key => $"Platform '{key}'",
        ImageKey key => $"Image index '{key}'",
    };

    public override string ToString() => this switch
    {
        PlatformKey key => key.ToString(),
        ImageKey key => key.ToString(),
    };
}

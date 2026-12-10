// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;

internal interface IStagedArtifact
{
    ArtifactKey Key { get; }

    RepositoryLocation Source { get; }

    RepositoryLocation Destination { get; }

    string Digest { get; }

    IReadOnlyList<string> Tags { get; }
}

internal static class StagedArtifactExtensions
{
    extension(IStagedArtifact stagedArtifact)
    {
        public bool IsAlreadyAtDestination => stagedArtifact.Source == stagedArtifact.Destination;
    }
}

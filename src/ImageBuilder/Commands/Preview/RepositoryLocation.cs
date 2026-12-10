// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal readonly record struct RepositoryLocation
{
    public RepositoryLocation(string registry, string repository)
    {
        Registry = RegistryTarget.NormalizeRegistry(registry);
        Repository = repository;
    }

    public string Registry { get; }

    public string Repository { get; }

    public string WithTag(string tag) => $"{Registry}/{Repository}:{tag}";

    public string WithDigest(string digest) => $"{Registry}/{Repository}@{digest}";

    public override string ToString() => $"{Registry}/{Repository}";
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed record ManifestLoadFailure(string Path, string Reason);

public sealed record UnknownPlatformKeys(IReadOnlyList<PlatformKey> Keys);

public sealed record NoMatchingLocalPlatform(string LocalPlatform);

public sealed record MissingDockerfile(PlatformKey Key, string Path);

public sealed record MissingDockerfiles(IReadOnlyList<MissingDockerfile> Missing);

public sealed record MissingPushRegistry;

public sealed record UntaggedPlatforms(IReadOnlyList<PlatformKey> Keys);

public sealed record RegistryAuthFailure(string Registry, string Reason);

public readonly union RegistryLoginError(RegistryAuthFailure, DockerCommandError);

public sealed record OutputWriteFailure(string Path, string Reason);

public readonly union BuildxError(
    ManifestLoadFailure,
    UnknownPlatformKeys,
    NoMatchingLocalPlatform,
    MissingDockerfiles,
    MissingPushRegistry,
    UntaggedPlatforms,
    RegistryLoginError,
    DockerCommandError,
    GetPlatformError,
    PushError,
    OutputWriteFailure);

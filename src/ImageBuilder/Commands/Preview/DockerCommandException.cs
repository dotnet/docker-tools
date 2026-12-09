// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal sealed class DockerCommandException(IEnumerable<string> arguments, int exitCode)
    : Exception($"Command 'docker {string.Join(' ', arguments)}' exited with exit code {exitCode}.");

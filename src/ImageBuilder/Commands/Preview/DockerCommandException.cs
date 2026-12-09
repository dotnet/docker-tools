// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using Microsoft.DotNet.DockerTools.Common;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal sealed class DockerCommandException : Exception
{
    public DockerCommandException(IEnumerable<string> arguments, int exitCode)
        : base($"Command 'docker {string.Join(' ', arguments)}' exited with exit code {exitCode}.")
    {
    }

    public DockerCommandException(ProcessFailedToStart failed)
        : base(failed.Format(), failed.Exception)
    {
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

/// <summary>
/// Represents the result of running a Docker CLI command.
/// </summary>
/// <param name="Arguments">The arguments passed to the Docker CLI. Must not contain secrets.</param>
/// <param name="ProcessOutput">The captured process output and exit status.</param>
internal sealed record DockerCommandResult(IReadOnlyList<string> Arguments, ProcessTextOutput ProcessOutput)
{
    public DockerCommandResult EnsureSuccessExitCode()
    {
        if (ProcessOutput.ExitStatus.ExitCode != 0)
        {
            throw new DockerCommandException(Arguments, ProcessOutput.ExitStatus.ExitCode);
        }

        return this;
    }
}

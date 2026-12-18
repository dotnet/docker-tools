// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Logging.Console;

namespace Microsoft.DotNet.ImageBuilder.Logging;

/// <summary>
/// Options for <see cref="ConciseConsoleFormatter"/>.
/// </summary>
internal sealed class ConciseConsoleFormatterOptions : ConsoleFormatterOptions
{
    /// <summary>
    /// Whether to write ANSI color codes.
    /// </summary>
    public bool IsColorEnabled { get; set; }
}

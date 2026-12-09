// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace Microsoft.DotNet.DockerTools.Common;

/// <summary>
/// Represents a failure to start an external process.
/// </summary>
/// <param name="FileName">The executable that failed to start.</param>
/// <param name="Arguments">The formatted arguments passed to the executable.</param>
/// <param name="Exception">The underlying exception thrown when starting the process, if any.</param>
public sealed record ProcessFailedToStart(
    string FileName,
    string Arguments,
    Exception? Exception)
{
    public string Format() =>
        Exception?.Message is { Length: > 0 } reason
            ? $"Failed to start '{FileName} {Arguments}': {reason}"
            : $"Failed to start '{FileName} {Arguments}'.";
}

/// <summary>
/// Runs external processes and captures their output.
/// </summary>
public interface IProcessRunner
{
    /// <summary>
    /// Runs an external process.
    /// </summary>
    /// <param name="fileName">The executable to run.</param>
    /// <param name="arguments">The arguments passed to the executable.</param>
    /// <param name="workingDirectory">
    /// The process working directory, or <see langword="null"/> to use the current directory.
    /// </param>
    /// <param name="environment">
    /// Environment variables set for the process, or <see langword="null"/> for no overrides.
    /// </param>
    /// <param name="standardInput">
    /// Optional text written to the process's standard input before closing the stream, or <see langword="null"/>.
    /// </param>
    /// <param name="onOutputLine">
    /// An optional callback invoked for each line written to standard output or standard error.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the process.</param>
    /// <returns>The captured process output, or <see cref="ProcessFailedToStart"/> if the process could not be started.</returns>
    Task<Result<ProcessTextOutput, ProcessFailedToStart>> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null,
        string? standardInput = null,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);
}

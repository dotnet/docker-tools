// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Microsoft.DotNet.DockerTools.Common;

/// <summary>
/// Runs external processes using <see cref="Process"/>.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    /// <inheritdoc/>
    public async Task<Result<ProcessTextOutput, ProcessFailedToStart>> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null,
        string? standardInput = null,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        ProcessStartInfo startInfo = new(fileName)
        {
            RedirectStandardInput = standardInput is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
        {
            startInfo.KillOnParentExit = true;
        }

        if (workingDirectory is not null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach ((string key, string value) in environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        string argumentsText = string.Join(' ', startInfo.ArgumentList);

        Process? startedProcess;
        try
        {
            startedProcess = Process.Start(startInfo);
        }
        catch (Win32Exception ex)
        {
            return new ProcessFailedToStart(fileName, argumentsText, ex);
        }

        if (startedProcess is null)
        {
            return new ProcessFailedToStart(fileName, argumentsText, Exception: null);
        }

        using Process process = startedProcess;

        Task stdinTask = standardInput is not null
            ? WriteStandardInputAsync(process, standardInput, cancellationToken)
            : Task.CompletedTask;

        try
        {
            StringBuilder stdout = new();
            StringBuilder stderr = new();

            await foreach (ProcessOutputLine line in process.ReadAllLinesAsync(cancellationToken))
            {
                onOutputLine?.Invoke(line);

                if (line.StandardError)
                {
                    stderr.AppendLine(line.Content);
                }
                else
                {
                    stdout.AppendLine(line.Content);
                }
            }

            await stdinTask;

            ProcessExitStatus exitStatus = await process.WaitForExitStatusAsync(cancellationToken);
            if (exitStatus.Canceled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            return new ProcessTextOutput(exitStatus, stdout.ToString(), stderr.ToString(), process.Id);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // The process may have already exited.
            }

            try
            {
                await stdinTask;
            }
            catch (OperationCanceledException)
            {
            }

            throw;
        }
    }

    private static async Task WriteStandardInputAsync(
        Process process,
        string standardInput,
        CancellationToken cancellationToken)
    {
        try
        {
            await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process may have exited before reading all of standard input.
            // Its exit code and stderr will capture the failure.
        }
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public sealed record ProcessError(
    string FileName,
    string Arguments,
    ProcessTextOutput Output);

public sealed class ProcessRunner(ILogger<ProcessRunner> logger)
{
    public async Task<Result<ProcessTextOutput, ProcessError>> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        Dictionary<string, string> environment,
        CancellationToken cancellationToken,
        LogLevel outputLogLevel = LogLevel.Information)
    {
        ProcessStartInfo startInfo = new(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
        {
            startInfo.KillOnParentExit = true;
        }

        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach ((string key, string value) in environment)
        {
            startInfo.Environment[key] = value;
        }

        string argumentsText = string.Join(' ', startInfo.ArgumentList);
        string environmentText = $"[{string.Join(", ", environment.Select(pair => $"{pair.Key}={pair.Value}"))}]";

        logger.Log(outputLogLevel, "Running: {FileName} {Arguments} (env: {Environment})", fileName, argumentsText, environmentText);

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start '{fileName} {argumentsText}'.");

        try
        {
            StringBuilder stdout = new();
            StringBuilder stderr = new();

            await foreach (ProcessOutputLine line in process.ReadAllLinesAsync(cancellationToken))
            {
                Console.WriteLine(line.Content);

                if (line.StandardError)
                {
                    stderr.AppendLine(line.Content);
                }
                else
                {
                    stdout.AppendLine(line.Content);
                }
            }

            ProcessExitStatus exitStatus = await process.WaitForExitStatusAsync(cancellationToken);
            if (exitStatus.Canceled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            ProcessTextOutput output = new(exitStatus, stdout.ToString(), stderr.ToString(), process.Id);
            return exitStatus.ExitCode != 0
                ? new ProcessError(fileName, argumentsText, output)
                : output;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            throw;
        }
    }
}

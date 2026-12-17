// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace Microsoft.DotNet.ImageBuilder.Logging;

/// <summary>
/// Formats each console log line as <c>[level] message</c>, without timestamps, categories, event IDs, or scopes.
/// </summary>
internal sealed class ConciseConsoleFormatter() : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "concise";

    private readonly bool _isColorEnabled = GetIsColorEnabled();

    public override void Write<TState>(
        in LogEntry<TState> logEntry,
        IExternalScopeProvider? scopeProvider,
        TextWriter textWriter)
    {
        string? message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (message is null && logEntry.Exception is null)
        {
            return;
        }

        LineFormat lineFormat = CreateLineFormat(logEntry.LogLevel);

        if (message is not null)
        {
            WriteLines(textWriter, lineFormat, message);
        }

        if (logEntry.Exception is not null)
        {
            WriteLines(textWriter, lineFormat, logEntry.Exception.ToString());
        }
    }

    private LineFormat CreateLineFormat(LogLevel logLevel)
    {
        string levelTag = $"[{GetLevelName(logLevel)}]";

        if (!_isColorEnabled)
        {
            return new LineFormat(Prefix: $"{levelTag} ", Suffix: "");
        }

        string levelColor = GetLevelColor(logLevel);

        // Low-priority lines are entirely colored (gray) so that higher-priority lines stand out.
        bool isLowPriority = logLevel <= LogLevel.Debug;
        if (isLowPriority)
        {
            return new LineFormat(Prefix: $"{levelColor}{levelTag} ", Suffix: AnsiColor.Reset);
        }

        return new LineFormat(Prefix: $"{levelColor}{levelTag}{AnsiColor.Reset} ", Suffix: "");
    }

    private static void WriteLines(TextWriter textWriter, LineFormat lineFormat, string text)
    {
        foreach (ReadOnlySpan<char> line in text.AsSpan().EnumerateLines())
        {
            textWriter.Write(lineFormat.Prefix);
            textWriter.Write(line);
            textWriter.WriteLine(lineFormat.Suffix);
        }
    }

    private static string GetLevelName(LogLevel logLevel) => logLevel switch
    {
        LogLevel.Trace => "trce",
        LogLevel.Debug => "dbug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "fail",
        LogLevel.Critical => "crit",
        _ => throw new ArgumentOutOfRangeException(nameof(logLevel), logLevel, null),
    };

    private static string GetLevelColor(LogLevel logLevel) => logLevel switch
    {
        LogLevel.Trace => AnsiColor.Gray,
        LogLevel.Debug => AnsiColor.Gray,
        LogLevel.Information => AnsiColor.Green,
        LogLevel.Warning => AnsiColor.Yellow,
        LogLevel.Error => AnsiColor.Red,
        LogLevel.Critical => AnsiColor.BoldRed,
        _ => throw new ArgumentOutOfRangeException(nameof(logLevel), logLevel, null),
    };

    // Mirrors the .NET console color rules: FORCE_COLOR and NO_COLOR override the redirection check.
    private static bool GetIsColorEnabled()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FORCE_COLOR")))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")))
        {
            return false;
        }

        return !Console.IsOutputRedirected;
    }

    private readonly record struct LineFormat(string Prefix, string Suffix);

    private static class AnsiColor
    {
        public const string Reset = "\e[0m";
        public const string Gray = "\e[90m";
        public const string Green = "\e[32m";
        public const string Yellow = "\e[33m";
        public const string Red = "\e[31m";
        public const string BoldRed = "\e[1;31m";
    }
}

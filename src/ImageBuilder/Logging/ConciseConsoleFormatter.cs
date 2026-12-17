// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace Microsoft.DotNet.ImageBuilder.Logging;

/// <summary>
/// Formats each console log line as <c>[level][scope]... message</c>, without timestamps, categories, or event IDs.
/// </summary>
internal sealed class ConciseConsoleFormatter() : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "concise";

    private const string ResetColor = "\e[0m";
    private const string ScopeColor = "\e[90m";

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

        string prefix = CreatePrefix(logEntry.LogLevel, scopeProvider);

        if (message is not null)
        {
            WriteLines(textWriter, prefix, message);
        }

        if (logEntry.Exception is not null)
        {
            WriteLines(textWriter, prefix, logEntry.Exception.ToString());
        }
    }

    private string CreatePrefix(LogLevel logLevel, IExternalScopeProvider? scopeProvider)
    {
        StringBuilder prefix = new();
        AppendTag(prefix, GetLevelName(logLevel), GetLevelColor(logLevel));

        scopeProvider?.ForEachScope(
            (scope, state) => state.Formatter.AppendTag(state.Prefix, scope?.ToString(), ScopeColor),
            (Formatter: this, Prefix: prefix));

        prefix.Append(' ');
        return prefix.ToString();
    }

    private void AppendTag(StringBuilder prefix, string? tag, string color)
    {
        if (string.IsNullOrEmpty(tag))
        {
            return;
        }

        if (_isColorEnabled)
        {
            prefix.Append(color).Append('[').Append(tag).Append(']').Append(ResetColor);
        }
        else
        {
            prefix.Append('[').Append(tag).Append(']');
        }
    }

    private static void WriteLines(TextWriter textWriter, string prefix, string text)
    {
        foreach (ReadOnlySpan<char> line in text.AsSpan().EnumerateLines())
        {
            textWriter.Write(prefix);
            textWriter.WriteLine(line);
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
        LogLevel.Trace => "\e[90m",
        LogLevel.Debug => "\e[36m",
        LogLevel.Information => "\e[32m",
        LogLevel.Warning => "\e[33m",
        LogLevel.Error => "\e[31m",
        LogLevel.Critical => "\e[1;31m",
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
}

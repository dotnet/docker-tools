// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.DotNet.ImageBuilder.Configuration;
using Microsoft.Extensions.Configuration;

namespace Microsoft.DotNet.ImageBuilder.Logging;

internal static class ConciseConsoleLoggingExtensions
{
    /// <summary>
    /// Logs to the console using <see cref="ConciseConsoleFormatter"/>.
    /// </summary>
    public static ILoggingBuilder AddConciseConsole(this ILoggingBuilder builder, IConfiguration configuration)
    {
        bool isColorEnabled = GetIsColorEnabled(configuration);

        // On Windows, the console logger strips ANSI codes from redirected output unless this .NET-specific
        // setting is present. Non-.NET child processes such as docker and git don't read it.
        if (isColorEnabled && OperatingSystem.IsWindows() && Console.IsOutputRedirected)
        {
            Environment.SetEnvironmentVariable("DOTNET_SYSTEM_CONSOLE_ALLOW_ANSI_COLOR_REDIRECTION", "1");
        }

        builder.AddConsole(options => options.FormatterName = ConciseConsoleFormatter.FormatterName);
        builder.AddConsoleFormatter<ConciseConsoleFormatter, ConciseConsoleFormatterOptions>(
            options => options.IsColorEnabled = isColorEnabled);

        return builder;
    }

    // Follows the .NET console color conventions (FORCE_COLOR, then NO_COLOR, then output redirection),
    // and enables color in Azure Pipelines, which renders ANSI colors even though it redirects output.
    private static bool GetIsColorEnabled(IConfiguration configuration)
    {
        if (!string.IsNullOrEmpty(configuration["FORCE_COLOR"]))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(configuration["NO_COLOR"]))
        {
            return false;
        }

        bool isAzurePipelines = configuration.IsAzurePipelines();
        return isAzurePipelines || !Console.IsOutputRedirected;
    }
}

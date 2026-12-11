// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Parsing;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal static class PreviewCliOptions
{
    public static Option<PlatformKey[]> CreatePlatformKeyOption(string description) =>
        new("--key")
        {
            Description = description,
            CustomParser = ParsePlatformKeys
        };

    private static PlatformKey[] ParsePlatformKeys(ArgumentResult argumentResult)
    {
        List<PlatformKey> keys = [];

        foreach (Token token in argumentResult.Tokens)
        {
            if (PlatformKey.TryParse(token.Value, out PlatformKey key))
            {
                keys.Add(key);
            }
            else
            {
                argumentResult.AddError(
                    $"'{token.Value}' is not a valid platform key (expected '{PlatformKey.Format}').");
            }
        }

        return keys.ToArray();
    }
}

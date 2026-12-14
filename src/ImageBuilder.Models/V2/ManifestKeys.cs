// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Microsoft.DotNet.ImageBuilder.Models.V2;

public readonly record struct ImageKey(string Repo, string Image)
{
    public const string Format = $"<repo>{KeyPatterns.Separator}<image>";

    public override string ToString() => $"{Repo}{KeyPatterns.Separator}{Image}";

    public static bool TryParse([NotNullWhen(true)] string? value, out ImageKey key)
    {
        if (value is null)
        {
            key = default;
            return false;
        }

        string[] parts = value.Split(KeyPatterns.Separator);
        if (parts.Length != 2 || !parts.All(KeyPatterns.Part.IsMatch))
        {
            key = default;
            return false;
        }

        key = new ImageKey(parts[0], parts[1]);
        return true;
    }
}

public readonly record struct PlatformKey(string Repo, string Image, string Platform)
{
    public const string Format = $"<repo>{KeyPatterns.Separator}<image>{KeyPatterns.Separator}<platform>";

    public override string ToString() => $"{Repo}{KeyPatterns.Separator}{Image}{KeyPatterns.Separator}{Platform}";

    public static bool TryParse([NotNullWhen(true)] string? value, out PlatformKey key)
    {
        if (value is null)
        {
            key = default;
            return false;
        }

        string[] parts = value.Split(KeyPatterns.Separator);
        if (parts.Length != 3 || !parts.All(KeyPatterns.Part.IsMatch))
        {
            key = default;
            return false;
        }

        key = new PlatformKey(parts[0], parts[1], parts[2]);
        return true;
    }
}

public readonly union ArtifactKey(PlatformKey, ImageKey)
{
    public override string ToString() => this switch
    {
        PlatformKey key => key.ToString(),
        ImageKey key => key.ToString(),
    };
}

internal static partial class KeyPatterns
{
    public const string Separator = "__";

    public const string Description = "letters and digits separated by single '.', '_' or '-'";

    private const string PartPattern = "[a-zA-Z0-9]+(?:[._-][a-zA-Z0-9]+)*";

    [GeneratedRegex($@"^{PartPattern}\z")]
    public static partial Regex Part { get; }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.DotNet.ImageBuilder.Models.V2;

internal sealed class PlatformKeyJsonConverter : JsonConverter<PlatformKey>
{
    public override PlatformKey Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? value = reader.GetString();
        if (!PlatformKey.TryParse(value, out PlatformKey platformKey))
        {
            throw new JsonException();
        }

        return platformKey;
    }

    public override void Write(Utf8JsonWriter writer, PlatformKey value, JsonSerializerOptions options)
    {
        string platformKey = value.ToString();
        writer.WriteStringValue(platformKey);
    }
}

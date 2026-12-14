// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal static class ManifestExtensions
{
    extension(Manifest manifest)
    {
        public string? GetRegistry(string? registryOverride)
        {
            if (!string.IsNullOrWhiteSpace(registryOverride))
            {
                return RegistryTarget.NormalizeRegistry(registryOverride);
            }

            if (!string.IsNullOrWhiteSpace(manifest.Registry))
            {
                return RegistryTarget.NormalizeRegistry(manifest.Registry);
            }

            return null;
        }
    }

    extension(ImagePlatform imagePlatform)
    {
        // Only Linux builds currently run on BuildKit (supporting --push, --build-context, and
        // --metadata-file provenance); Windows builds use the classic Docker builder.
        public bool SupportsBuildKit =>
            imagePlatform.Platform.StartsWith("linux/", StringComparison.OrdinalIgnoreCase);
    }
}

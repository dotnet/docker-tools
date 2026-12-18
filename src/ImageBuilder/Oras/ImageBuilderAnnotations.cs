// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.DotNet.ImageBuilder.Oras;

/// <summary>
/// OCI annotation keys owned by ImageBuilder.
/// </summary>
public static class ImageBuilderAnnotations
{
    /// <summary>
    /// Marks an artifact as internal-only. Any command or process may set this annotation to
    /// <c>true</c> on any artifact. ImageBuilder never copies referrers marked this way when
    /// publishing images.
    /// </summary>
    public const string Internal = "vnd.microsoft.dotnet.imagebuilder.internal";

    /// <summary>
    /// Serialized map of base image references to their resolved digests.
    /// </summary>
    public const string BaseImages = "vnd.microsoft.imagebuilder.base-images";

    extension(ReferrerInfo referrer)
    {
        /// <summary>
        /// Whether the referrer is marked internal-only via <see cref="Internal"/>.
        /// </summary>
        public bool IsInternal =>
            referrer.Annotations?.TryGetValue(Internal, out string? value) == true
            && bool.TryParse(value, out bool isInternal)
            && isInternal;
    }
}

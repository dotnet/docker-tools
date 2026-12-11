// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.DotNet.ImageBuilder.Models;

/// <summary>
/// Thrown when an operation fails because of invalid user-provided configuration, such as CLI options or manifest
/// content.
/// </summary>
public sealed class ImageBuilderConfigurationException(string message) : Exception(message);

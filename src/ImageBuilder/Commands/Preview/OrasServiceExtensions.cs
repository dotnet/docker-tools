// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Oras;
using OrasProject.Oras.Oci;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal static class OrasServiceExtensions
{
    extension(IOrasService orasService)
    {
        public async Task<string> GetDigestAsync(string reference, CancellationToken cancellationToken)
        {
            try
            {
                Descriptor descriptor = await orasService.GetDescriptorAsync(reference, cancellationToken);
                return descriptor.Digest;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException($"Failed to resolve digest for '{reference}': {ex.Message}", ex);
            }
        }
    }
}

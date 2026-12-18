// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Net;
using System.Net.Http;
using OrasProject.Oras.Exceptions;

namespace Microsoft.DotNet.ImageBuilder.Oras;

public static class OrasExceptionExtensions
{
    extension(Exception exception)
    {
        /// <summary>
        /// Whether the exception means that the requested registry artifact doesn't exist.
        /// </summary>
        public bool IsNotFound =>
            exception is NotFoundException or HttpRequestException { StatusCode: HttpStatusCode.NotFound };
    }
}

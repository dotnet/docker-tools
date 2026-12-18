// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using Azure.Core;
using Azure.Identity;
using Microsoft.DotNet.ImageBuilder.Configuration;
using Microsoft.Extensions.Configuration;

namespace Microsoft.DotNet.ImageBuilder;

internal sealed class AzureTokenCredentialProvider(IConfiguration configuration) : IAzureTokenCredentialProvider
{
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, TokenCredential> _credentialsCache = [];
    private readonly string _systemAccessToken = Environment.GetEnvironmentVariable("SYSTEM_ACCESSTOKEN") ?? "";

    /// <summary>
    /// Get a TokenCredential for the specified service connection. Service connections only work in the context of an
    /// Azure Pipeline, which must set the SYSTEM_ACCESSTOKEN environment variable. Outside of Azure Pipelines,
    /// the ambient Azure CLI login is used when no service connection is provided.
    /// </summary>
    /// <remarks>
    /// The returned TokenCredential handles token caching and refresh automatically via the Azure SDK.
    /// Tokens are refreshed when they are close to expiring, so long-running operations will not fail
    /// due to token expiration.
    /// </remarks>
    /// <param name="serviceConnection">Details about the Azure DevOps service connection to use.</param>
    /// <returns>A <see cref="TokenCredential"/> that can be used to authenticate to Azure services.</returns>
    public TokenCredential GetCredential(IServiceConnection? serviceConnection)
    {
        // Cache by service connection ID only. The TokenCredential handles different scopes internally.
        string cacheKey = serviceConnection?.Id ?? "default";

        return LockHelper.DoubleCheckedLockLookup(
            lockObj: _cacheLock,
            dictionary: _credentialsCache,
            key: cacheKey,
            getValue: () =>
            {
                TokenCredential? credential = null;

                if (serviceConnection is not null
                    // System.CommandLine can instantiate this class with default values (null) when it is not provided
                    // on the command line, so we need to check for null values.
                    && !string.IsNullOrEmpty(serviceConnection.ClientId)
                    && !string.IsNullOrEmpty(serviceConnection.TenantId)
                    && !string.IsNullOrEmpty(serviceConnection.Id))
                {
                    if (string.IsNullOrWhiteSpace(_systemAccessToken))
                    {
                        throw new InvalidOperationException(
                            $"""
                            Attempted to get Service Connection credential but SYSTEM_ACCESSTOKEN environment variable was not set.
                            Service connection details: {serviceConnection}
                            """);
                    }

                    credential = new AzurePipelinesCredential(
                        serviceConnection.TenantId,
                        serviceConnection.ClientId,
                        serviceConnection.Id,
                        _systemAccessToken);
                }

                if (credential is not null)
                {
                    return credential;
                }

                // In Azure Pipelines, authentication must come from a service connection, never from ambient state.
                if (configuration.IsAzurePipelines())
                {
                    throw new InvalidOperationException(
                        "Attempted to get an Azure Pipelines Credential but no service connection was provided.");
                }

                // Outside of Azure Pipelines, use the ambient Azure CLI login (e.g. `az login` for local development).
                return new AzureCliCredential();
            });
    }
}

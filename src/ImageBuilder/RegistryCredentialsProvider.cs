// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Threading.Tasks;
using Azure;
using Azure.Containers.ContainerRegistry;
using Azure.Core;
using Azure.Identity;
using Microsoft.DotNet.ImageBuilder.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.DotNet.ImageBuilder;

public class RegistryCredentialsProvider(
    IAzureTokenCredentialProvider tokenCredentialProvider,
    IRegistryResolver registryResolver,
    IConfiguration configuration,
    ILogger<RegistryCredentialsProvider> logger
) : IRegistryCredentialsProvider
{
    // Re-exchange a cached refresh token slightly before it expires so it isn't used past its lifetime.
    private static readonly TimeSpan RefreshBuffer = TimeSpan.FromMinutes(5);

    // Cache refresh tokens per-registry to prevent rate limit/throttling errors from many parallel requests.
    private readonly ConcurrentDictionary<string, CachedRefreshToken> _refreshTokenCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _refreshTokenLocks =
        new(StringComparer.OrdinalIgnoreCase);

    // Guards the Azure CLI fallback state below so each outcome is determined once and read consistently.
    private readonly SemaphoreSlim _azureCliLock = new(1, 1);
    private bool? _isAzureCliAvailable;
    private readonly HashSet<string> _registriesUsingAnonymousAccess = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Dynamically gets the RegistryCredentials for the specified registry in the following order of preference:
    ///     1. If we have authentication configured (e.g., service connection for ACR), use Azure SDK for authentication.
    ///     2. If we don't have authentication configured, try to read the username/password passed in from the command line.
    ///     3. Outside of Azure Pipelines, if the registry is an ACR, try the ambient Azure CLI login.
    ///     4. Return null if there are no credentials to be found.
    /// </summary>
    /// <param name="registry">The container registry to get credentials for.</param>
    /// <param name="credsHost">Optional host providing CLI credential overrides.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>Registry credentials</returns>
    public async ValueTask<RegistryCredentials?> GetCredentialsAsync(
        string registry,
        IRegistryCredentialsHost? credsHost,
        CancellationToken cancellationToken)
    {
        RegistryInfo registryInfo = registryResolver.Resolve(registry, credsHost);

        if (registryInfo.RegistryAuthentication?.ServiceConnection is { } serviceConnection)
        {
            // If we're here, we have authentication configured with a service
            // connection we can use for authentication.
            Acr acr = Acr.Parse(registryInfo.EffectiveRegistry);
            CachedRefreshToken refreshToken = await GetRefreshTokenAsync(
                acr,
                serviceConnection,
                cancellationToken);

            return CreateRegistryCredentials(refreshToken);
        }

        // Fall back to credentials explicitly passed in via command line.
        if (registryInfo.ExplicitCredentials is not null)
        {
            return registryInfo.ExplicitCredentials;
        }

        // Outside of Azure Pipelines, fall back to the ambient Azure CLI login for ACRs that aren't configured,
        // e.g. for local development. In Azure Pipelines, the publish configuration is the only source of auth.
        bool canUseAzureCli = Acr.IsLoginServer(registryInfo.EffectiveRegistry) && !configuration.IsAzurePipelines();
        if (canUseAzureCli)
        {
            return await GetAzureCliCredentialsAsync(Acr.Parse(registryInfo.EffectiveRegistry), cancellationToken);
        }

        return null;
    }

    /// <summary>
    /// Gets credentials for an ACR from the ambient Azure CLI login. Returns null, so the registry is accessed
    /// anonymously, if the Azure CLI login can't be used or doesn't grant access to the registry.
    /// </summary>
    private async Task<RegistryCredentials?> GetAzureCliCredentialsAsync(Acr acr, CancellationToken cancellationToken)
    {
        // A token is only cached after Azure CLI authentication succeeded, so reuse it without taking the lock.
        if (TryGetFreshRefreshToken(acr, out CachedRefreshToken? cachedRefreshToken))
        {
            return CreateRegistryCredentials(cachedRefreshToken);
        }

        await _azureCliLock.WaitAsync(cancellationToken);
        try
        {
            if (_isAzureCliAvailable is false || _registriesUsingAnonymousAccess.Contains(acr.Server))
            {
                return null;
            }

            CachedRefreshToken refreshToken = await GetRefreshTokenAsync(
                acr,
                serviceConnection: null,
                cancellationToken);

            _isAzureCliAvailable = true;
            return CreateRegistryCredentials(refreshToken);
        }
        catch (AuthenticationFailedException ex)
        {
            // The Azure CLI login can't be used at all (not installed, not logged in, or needs interaction).
            logger.LogDebug(
                "Azure CLI credentials are unavailable. Accessing unconfigured registries anonymously: {Reason}",
                ex.Message);

            _isAzureCliAvailable = false;
            return null;
        }
        catch (RequestFailedException ex)
            when (ex.Status is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden)
        {
            // The Azure CLI login works, but the registry rejected it.
            logger.LogDebug(
                "Azure CLI credentials don't grant access to {Registry}. Accessing it anonymously: {Reason}",
                acr.Server,
                ex.Message);

            _registriesUsingAnonymousAccess.Add(acr.Server);
            return null;
        }
        finally
        {
            _azureCliLock.Release();
        }
    }

    // ACR login is an empty GUID as the username with the ACR refresh token as the password.
    private static RegistryCredentials CreateRegistryCredentials(CachedRefreshToken refreshToken) =>
        new(Guid.Empty.ToString(), refreshToken.RefreshToken);

    private bool TryGetFreshRefreshToken(Acr acr, [NotNullWhen(true)] out CachedRefreshToken? refreshToken) =>
        _refreshTokenCache.TryGetValue(acr.Server, out refreshToken)
        && !refreshToken.ShouldRefresh(DateTimeOffset.UtcNow, RefreshBuffer);

    private async Task<CachedRefreshToken> GetRefreshTokenAsync(
        Acr acr,
        IServiceConnection? serviceConnection,
        CancellationToken ct)
    {
        if (TryGetFreshRefreshToken(acr, out CachedRefreshToken? refreshToken))
        {
            return refreshToken;
        }

        SemaphoreSlim refreshTokenLock = _refreshTokenLocks.GetOrAdd(acr.Server, _ => new SemaphoreSlim(1, 1));
        await refreshTokenLock.WaitAsync(ct);

        try
        {
            if (TryGetFreshRefreshToken(acr, out refreshToken))
            {
                return refreshToken;
            }

            refreshToken = await ExchangeAadTokenForAcrRefreshTokenAsync(acr, serviceConnection, ct);
            _refreshTokenCache[acr.Server] = refreshToken;
            return refreshToken;
        }
        finally
        {
            refreshTokenLock.Release();
        }
    }

    private async Task<CachedRefreshToken> ExchangeAadTokenForAcrRefreshTokenAsync(
        Acr acr,
        IServiceConnection? serviceConnection,
        CancellationToken ct)
    {
        // Get AAD/Entra access token
        TokenCredential tokenCredential = tokenCredentialProvider.GetCredential(serviceConnection);
        TokenRequestContext tokenRequestContext = new TokenRequestContext([AzureScopes.Default]);
        AccessToken accessToken = await tokenCredential.GetTokenAsync(tokenRequestContext, ct);

        // Exchange for ACR refresh token
        ContainerRegistryClient registryClient = new(acr.RegistryUri, tokenCredential);
        Response<AcrRefreshToken> response = await registryClient.ExchangeAadAccessTokenForAcrRefreshTokenAsync(
            service: acr.Server,
            tenant: serviceConnection?.TenantId,
            refreshToken: null,
            accessToken: accessToken.Token,
            ct
        );

        return CachedRefreshToken.Create(response.Value.RefreshToken);
    }

    // An exchanged ACR refresh token paired with its expiration, parsed once when the token is obtained.
    private sealed record CachedRefreshToken(string RefreshToken, DateTimeOffset Expiration)
    {
        // Used when an ACR refresh token's expiration can't be read from its JWT payload.
        private static readonly TimeSpan FallbackLifetime = TimeSpan.FromMinutes(30);

        public static CachedRefreshToken Create(string refreshToken)
        {
            DateTimeOffset expiration = GetExpiration(refreshToken);
            return new CachedRefreshToken(refreshToken, expiration);
        }

        public bool ShouldRefresh(DateTimeOffset now, TimeSpan refreshBuffer) =>
            Expiration - now <= refreshBuffer;

        private static DateTimeOffset GetExpiration(string refreshToken)
        {
            try
            {
                JwtSecurityTokenHandler handler = new();
                if (handler.CanReadToken(refreshToken))
                {
                    JwtSecurityToken token = handler.ReadJwtToken(refreshToken);
                    return token.ValidTo;
                }
            }
            catch (Exception exception) when (exception is ArgumentException or SecurityTokenMalformedException)
            {
            }

            // Fall back to sane default
            return DateTimeOffset.UtcNow + FallbackLifetime;
        }
    }
}

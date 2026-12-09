// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Threading.Tasks;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal sealed class RegistryAuthenticator(
    IRegistryCredentialsProvider credentialsProvider,
    DockerCli dockerCli,
    ILogger<RegistryAuthenticator> logger)
{
    public async Task<IAsyncDisposable> LoginAsync(
        string? registry,
        CancellationToken cancellationToken)
    {
        if (registry is null)
        {
            return new LoginLease(null, dockerCli, logger);
        }

        RegistryCredentials? credentials;
        try
        {
            credentials = await credentialsProvider.GetCredentialsAsync(
                registry: registry,
                credsHost: null,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Failed to authenticate with registry '{registry}': {ex.Message}", ex);
        }

        if (credentials is null)
        {
            return new LoginLease(null, dockerCli, logger);
        }

        await dockerCli.LoginAsync(registry, credentials, cancellationToken);
        return new LoginLease(registry, dockerCli, logger);
    }

    private sealed class LoginLease(string? loggedInRegistry, DockerCli dockerCli, ILogger logger) : IAsyncDisposable
    {
        private string? _loggedInRegistry = loggedInRegistry;

        public async ValueTask DisposeAsync()
        {
            string? registry = _loggedInRegistry;
            _loggedInRegistry = null;

            if (registry is null)
            {
                return;
            }

            try
            {
                await dockerCli.LogoutAsync(registry, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to log out of registry '{Registry}'.", registry);
            }
        }
    }
}

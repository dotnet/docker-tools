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
            return NoLogin.Instance;
        }

        RegistryCredentials? credentials = await credentialsProvider.GetCredentialsAsync(
            registry: registry,
            credsHost: null,
            cancellationToken: cancellationToken);

        if (credentials is null)
        {
            return NoLogin.Instance;
        }

        await dockerCli.LoginAsync(registry, credentials, cancellationToken);
        return new LoginLease(registry, dockerCli, logger);
    }

    private sealed class LoginLease(string registry, DockerCli dockerCli, ILogger logger) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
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

    private sealed class NoLogin : IAsyncDisposable
    {
        public static NoLogin Instance { get; } = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

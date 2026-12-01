// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Net.Http;
using System.Threading.Tasks;
using Azure;
using Azure.Identity;
using Microsoft.DotNet.DockerTools.Common;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal sealed class RegistrySession : IAsyncDisposable
{
    private string? _loggedInRegistry;
    private readonly DockerImageBuilder _dockerImageBuilder;
    private readonly ILogger _logger;

    private RegistrySession(string? loggedInRegistry, DockerImageBuilder dockerImageBuilder, ILogger logger)
    {
        _loggedInRegistry = loggedInRegistry;
        _dockerImageBuilder = dockerImageBuilder;
        _logger = logger;
    }

    public static async Task<Result<RegistrySession, RegistryLoginError>> LoginAsync(
        string? registry,
        IRegistryCredentialsProvider credentialsProvider,
        DockerImageBuilder dockerImageBuilder,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(registry))
        {
            return new RegistrySession(null, dockerImageBuilder, logger);
        }

        string normalizedRegistry = registry.TrimEnd('/');
        RegistryCredentials? credentials;
        try
        {
            credentials = await credentialsProvider.GetCredentialsAsync(
                normalizedRegistry,
                credsHost: null,
                cancellationToken);
        }
        catch (Exception ex) when (
            ex is AuthenticationFailedException
            or RequestFailedException
            or HttpRequestException)
        {
            return (RegistryLoginError)new RegistryAuthFailure(normalizedRegistry, ex.Message);
        }

        if (credentials is null)
        {
            return new RegistrySession(null, dockerImageBuilder, logger);
        }

        return await dockerImageBuilder
            .LoginAsync(normalizedRegistry, credentials, cancellationToken)
            .MapError(error => (RegistryLoginError)error)
            .Map(_ => new RegistrySession(normalizedRegistry, dockerImageBuilder, logger));
    }

    public async ValueTask DisposeAsync()
    {
        string? registry = _loggedInRegistry;
        _loggedInRegistry = null;

        if (registry is null)
        {
            return;
        }

        Result<Unit, DockerCommandError> logoutResult = await _dockerImageBuilder
            .LogoutAsync(registry, CancellationToken.None);

        if (logoutResult is DockerCommandError logoutError)
        {
            string message = BuildxCommand.FormatError(logoutError);
            _logger.LogWarning("Failed to log out of registry '{Registry}': {Error}", registry, message);
        }
    }
}

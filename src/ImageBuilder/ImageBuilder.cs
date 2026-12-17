// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.DotNet.DockerTools.Common;
using Microsoft.DotNet.ImageBuilder.Commands;
using Microsoft.DotNet.ImageBuilder.Commands.Preview;
using Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;
using Microsoft.DotNet.ImageBuilder.Commands.Preview.Publish;
using Microsoft.DotNet.ImageBuilder.Commands.Signing;
using Microsoft.DotNet.ImageBuilder.Configuration;
using Microsoft.DotNet.ImageBuilder.Logging;
using Microsoft.DotNet.ImageBuilder.Oras;
using Microsoft.DotNet.ImageBuilder.RateLimiting;
using Microsoft.DotNet.ImageBuilder.Services;
using Microsoft.DotNet.ImageBuilder.Signing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging.Console;
using Polly;
using ICommand = Microsoft.DotNet.ImageBuilder.Commands.ICommand;

namespace Microsoft.DotNet.ImageBuilder;

public static class ImageBuilder
{
    public static IHost CreateAppHost()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();

        // Configuration
        builder.AddPublishConfiguration();
        builder.AddBuildConfiguration();

        bool isPreviewEnabled = builder.Configuration["IMAGEBUILDER_PREVIEW"] == "1";

        // Logging
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        if (isPreviewEnabled)
        {
            builder.Logging.AddFilter("Polly", LogLevel.Warning);
            builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
            builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
            builder.Logging.AddFilter("Microsoft.Extensions.Hosting", LogLevel.Warning);

            // Azure Pipelines renders ANSI colors, but redirects output, which disables colors by default.
            // FORCE_COLOR is honored by both the console logger and ConciseConsoleFormatter.
            bool isAzurePipelines = !string.IsNullOrEmpty(builder.Configuration["TF_BUILD"]);
            bool isColorDisabled = !string.IsNullOrEmpty(builder.Configuration["NO_COLOR"]);
            if (isAzurePipelines && !isColorDisabled)
            {
                Environment.SetEnvironmentVariable("FORCE_COLOR", "1");
            }

            builder.Logging.AddConsole(options => options.FormatterName = ConciseConsoleFormatter.FormatterName);
            builder.Logging.AddConsoleFormatter<ConciseConsoleFormatter, ConsoleFormatterOptions>();
        }
        else
        {
            // Keep these options in sync with the updater's logging configuration in src/ImageBuilder.Updater/Program.cs.
            builder.Logging.AddSimpleConsole(options =>
            {
                options.IncludeScopes = true;
                options.SingleLine = true;
                options.TimestampFormat = "HH:mm:ss ";
            });
        }

        // Register abstractions
        builder.Services.AddSingleton<IFileSystem, FileSystem>();
        builder.Services.AddSingleton<IArtifactService, ArtifactService>();

        // Register services
        builder.Services.AddSingleton<IAzdoGitHttpClientFactory, AzdoGitHttpClientFactory>();
        builder.Services.AddSingleton<IAzureTokenCredentialProvider, AzureTokenCredentialProvider>();
        builder.Services.AddSingleton<IAcrClientFactory, AcrClientFactory>();
        builder.Services.AddSingleton<IAcrContentClientFactory, AcrContentClientFactory>();
        builder.Services.AddSingleton<IAcrImageImporter, AcrImageImporter>();
        builder.Services.AddSingleton<ICopyImageService, CopyImageService>();
        builder.Services.AddSingleton<IDateTimeService, DateTimeService>();
        builder.Services.AddSingleton<IDockerService, DockerService>();
        builder.Services.AddSingleton<IEnvironmentService, EnvironmentService>();
        builder.Services.AddSingleton<IGitHubClientFactory, GitHubClientFactory>();
        builder.Services.AddSingleton<IGitService, GitService>();

        // Add ACR referrer-lookup rate limiting:
        // Singleton limiter holds the per-registry rate limiting state.
        builder.Services.AddSingleton<AcrReferrerRateLimiter>();
        // Transient handler gets instantiated for each client and uses the singleton rate limiter.
        builder.Services.AddTransient<AcrReferrerRateLimitingHandler>();

        builder.Services.ConfigureHttpClientDefaults(httpClientBuilder =>
        {
            HttpRetryStrategyOptions retryOptions = new HttpRetryStrategyOptions()
            {
                MaxRetryAttempts = 5,
                BackoffType = DelayBackoffType.Exponential,
                Delay = TimeSpan.FromSeconds(3),
                UseJitter = true,
            };
            // Don't retry for requests that might not be idempotent
            retryOptions.DisableForUnsafeHttpMethods();

            // Retry should be the outer-most policy. It retries on transient failures
            // (including HTTP 429) and respects Retry-After headers.
            httpClientBuilder.AddResilienceHandler(
                "image-builder-retry",
                pipeline => pipeline.AddRetry(retryOptions));
        });

        builder.Services.AddHttpClient(nameof(OrasDotNetService), httpClient =>
            // ORAS referrer lookups can intentionally wait in the rate-limiter queue longer
            // than HttpClient's 100s default timeout.
            httpClient.Timeout = Timeout.InfiniteTimeSpan)
            // Referrer-lookup rate limiting must be per-retry-attempt, otherwise retries would
            // eat up rate limited requests without acquiring additional rate limiting leases.
            .AddHttpMessageHandler<AcrReferrerRateLimitingHandler>()
            // Per-request timeout covers individual requests, and doesn't apply to the outer
            // retry policy.
            .AddResilienceHandler(
                "image-builder-oras-timeout",
                pipeline => pipeline.AddTimeout(TimeSpan.FromSeconds(10)));

        builder.Services.AddSingleton<IImageCacheService, ImageCacheService>();
        builder.Services.AddSingleton<IKustoClient, KustoClientWrapper>();
        builder.Services.AddSingleton<ILifecycleMetadataService, LifecycleMetadataService>();
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<IManifestJsonService, ManifestJsonService>();
        builder.Services.AddSingleton<IManifestServiceFactory, ManifestServiceFactory>();
        builder.Services.AddSingleton<IMarImageIngestionReporter, MarImageIngestionReporter>();
        builder.Services.AddSingleton<IMcrStatusClientFactory, McrStatusClientFactory>();
        builder.Services.AddSingleton<INotificationService, NotificationService>();
        builder.Services.AddSingleton<Notation.INotationClient, Notation.NotationClient>();
        builder.Services.AddSingleton<IOctokitClientFactory, OctokitClientFactory>();
        builder.Services.AddSingleton<IOrasService, OrasDotNetService>();
        builder.Services.AddSingleton<IOrasServiceFactory, OrasServiceFactory>();
        builder.Services.AddSingleton<IProcessService, ProcessService>();
        builder.Services.AddSingleton<IRegistryResolver, RegistryResolver>();
        builder.Services.AddSingleton<IRegistryCredentialsProvider, RegistryCredentialsProvider>();
        builder.Services.AddSingleton<IVssConnectionFactory, VssConnectionFactory>();

        builder.Services.AddSingleton<IEsrpSigningService, EsrpSigningService>();
        builder.Services.AddSingleton<IImageSigningService, ImageSigningService>();

        // Commands
        builder.Services.AddSingleton<ICommand, AttachLifecycleMetadataCommand>();
        builder.Services.AddSingleton<ICommand, BuildCommand>();
        builder.Services.AddSingleton<ICommand, CleanAcrImagesCommand>();
        builder.Services.AddSingleton<ICommand, CopyAcrImagesCommand>();
        builder.Services.AddSingleton<ICommand, CopyBaseImagesCommand>();
        builder.Services.AddSingleton<ICommand, CreateManifestListCommand>();
        builder.Services.AddSingleton<ICommand, GenerateBuildMatrixCommand>();
        builder.Services.AddSingleton<ICommand, GenerateDockerfilesCommand>();
        builder.Services.AddSingleton<ICommand, GenerateReadmesCommand>();
        builder.Services.AddSingleton<ICommand, GetBaseImageStatusCommand>();
        builder.Services.AddSingleton<ICommand, GetStaleImagesCommand>();
        builder.Services.AddSingleton<ICommand, IngestKustoImageInfoCommand>();
        builder.Services.AddSingleton<ICommand, MergeImageInfoCommand>();
        builder.Services.AddSingleton<ICommand, PostPublishNotificationCommand>();
        builder.Services.AddSingleton<ICommand, PublishImageInfoCommand>();
        builder.Services.AddSingleton<ICommand, PublishMcrDocsCommand>();
        builder.Services.AddSingleton<ICommand, PullImagesCommand>();
        builder.Services.AddSingleton<ICommand, QueueBuildCommand>();
        builder.Services.AddSingleton<ICommand, ShowImageStatsCommand>();
        builder.Services.AddSingleton<ICommand, ShowManifestSchemaCommand>();
        builder.Services.AddSingleton<ICommand, SignImagesCommand>();
        builder.Services.AddSingleton<ICommand, TrimUnchangedPlatformsCommand>();
        builder.Services.AddSingleton<ICommand, UpdateCommand>();
        builder.Services.AddSingleton<ICommand, VerifySignaturesCommand>();
        builder.Services.AddSingleton<ICommand, WaitForMcrDocIngestionCommand>();
        builder.Services.AddSingleton<ICommand, WaitForMcrImageIngestionCommand>();

        if (isPreviewEnabled)
        {
            builder.Services.AddSingleton(Console.Out);
            builder.Services.AddSingleton<IProcessRunner, ProcessRunner>();
            builder.Services.AddSingleton<DockerCli>();
            builder.Services.AddSingleton<DockerImageBuilder>();
            builder.Services.AddSingleton<ImageInfoMetadataService>();
            builder.Services.AddSingleton<ImagePublisher>();
            builder.Services.AddSingleton<ICommand, BuildxCommand>();
            builder.Services.AddSingleton<ICommand, CheckBaseImagesCommand>();
            builder.Services.AddSingleton<ICommand, GraphCommand>();
            builder.Services.AddSingleton<ICommand, ListCommand>();
            builder.Services.AddSingleton<ICommand, MergeCommand>();
            builder.Services.AddSingleton<ICommand, PublishCommand>();
            builder.Services.AddSingleton<ICommand, TreeCommand>();
        }

        return builder.Build();
    }
}

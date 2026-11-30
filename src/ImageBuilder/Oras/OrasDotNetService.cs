// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Signing;
using Microsoft.Extensions.Caching.Memory;
using OrasProject.Oras;
using OrasProject.Oras.Oci;
using OrasProject.Oras.Registry;
using OrasProject.Oras.Registry.Remote;
using OrasProject.Oras.Registry.Remote.Auth;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace Microsoft.DotNet.ImageBuilder.Oras;

/// <summary>
/// ORAS .NET library implementation for resolving OCI descriptors and pushing Notary v2 signatures.
/// </summary>
public class OrasDotNetService(
    IRegistryCredentialsProvider credentialsProvider,
    IHttpClientFactory httpClientFactory,
    IMemoryCache cache,
    IFileSystem fileSystem,
    ILogger<OrasDotNetService> logger,
    IRegistryCredentialsHost? credentialsHost = null)
        : IOrasService
{
    /// <summary>
    /// Media type for COSE signature envelopes per the Notary v2 spec.
    /// </summary>
    private const string CoseMediaType = "application/cose";

    /// <summary>
    /// Annotation key for the certificate chain thumbprints per the Notary v2 spec.
    /// </summary>
    private const string CertificateChainAnnotation = "io.cncf.notary.x509chain.thumbprint#S256";

    private const int PushMaxRetryAttempts = 2;

    private readonly ConcurrentDictionary<string, byte> _repositoriesWithEmptyBlob = new();
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly Cache _orasCache = new(cache);
    private readonly IFileSystem _fileSystem = fileSystem;
    private readonly ILogger<OrasDotNetService> _logger = logger;
    private readonly OrasCredentialProviderAdapter _credentialProvider = new(credentialsProvider, credentialsHost);

    private readonly ResiliencePipeline _pushSignatureRetryPipeline = CreatePushRetryPipeline(logger, "signature");
    private readonly ResiliencePipeline _pushArtifactRetryPipeline = CreatePushRetryPipeline(logger, "artifact");

    /// <inheritdoc/>
    public async Task<Descriptor> GetDescriptorAsync(string reference, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        _logger.LogDebug("Fetching descriptor for reference: {Reference}", reference);

        long startTime = Stopwatch.GetTimestamp();
        Repository repository = CreateRepository(reference);
        Descriptor descriptor = await repository.ResolveAsync(reference, cancellationToken);

        TimeSpan elapsed = Stopwatch.GetElapsedTime(startTime);
        _logger.LogDebug(
            "Resolved descriptor: mediaType={MediaType}, digest={Digest}, size={Size} in {Elapsed}",
            descriptor.MediaType, descriptor.Digest, descriptor.Size, elapsed);

        return descriptor;
    }

    /// <inheritdoc/>
    public async Task<ManifestQueryResult> GetManifestAsync(string reference, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        _logger.LogDebug("Fetching manifest for reference: {Reference}", reference);

        long startTime = Stopwatch.GetTimestamp();
        Repository repository = CreateRepository(reference);
        (Descriptor descriptor, Stream content) = await repository.FetchAsync(reference, cancellationToken);

        string json;
        await using (content)
        using (StreamReader reader = new(content))
        {
            json = await reader.ReadToEndAsync(cancellationToken);
        }

        JsonObject manifest = (JsonObject)(JsonNode.Parse(json)
            ?? throw new InvalidOperationException($"Invalid JSON manifest for '{reference}': {json}"));

        TimeSpan elapsed = Stopwatch.GetElapsedTime(startTime);
        _logger.LogDebug(
            "Fetched manifest: mediaType={MediaType}, digest={Digest}, size={Size} in {Elapsed}",
            descriptor.MediaType, descriptor.Digest, descriptor.Size, elapsed);

        return new ManifestQueryResult(descriptor.Digest, manifest);
    }

    /// <inheritdoc/>
    public async Task<string> PushSignatureAsync(
        Descriptor subjectDescriptor,
        PayloadSigningResult result,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subjectDescriptor);
        ArgumentNullException.ThrowIfNull(result);

        byte[] payloadBytes = await _fileSystem.ReadAllBytesAsync(result.SignedPayloadFilePath, cancellationToken);
        Descriptor signatureLayerDescriptor = Descriptor.Create(payloadBytes, CoseMediaType);

        return await _pushSignatureRetryPipeline.ExecuteAsync(
            ct => PushSignatureAttemptAsync(subjectDescriptor, result, signatureLayerDescriptor, payloadBytes, ct),
            cancellationToken);
    }

    private async ValueTask<string> PushSignatureAttemptAsync(
        Descriptor subjectDescriptor,
        PayloadSigningResult result,
        Descriptor signatureLayerDescriptor,
        byte[] payloadBytes,
        CancellationToken cancellationToken)
    {
        Repository repository = CreateRepository(result.ImageName);

        using MemoryStream payloadStream = new(payloadBytes);
        await repository.PushAsync(signatureLayerDescriptor, payloadStream, cancellationToken);
        await EnsureEmptyBlobPushedAsync(repository, cancellationToken);

        Dictionary<string, string> annotations = new()
        {
            [CertificateChainAnnotation] = result.CertificateChain
        };

        PackManifestOptions options = new()
        {
            ManifestAnnotations = annotations,
            Subject = subjectDescriptor,
            Config = Descriptor.Empty,
            Layers = [signatureLayerDescriptor]
        };

        _logger.LogDebug("Pushing signature for {ImageName}", result.ImageName);

        long startTime = Stopwatch.GetTimestamp();
        Descriptor signatureDescriptor =
            await Packer.PackManifestAsync(
                pusher: repository,
                version: Packer.ManifestVersion.Version1_1,
                artifactType: OciArtifactType.NotarySignatureV2,
                options: options,
                cancellationToken);

        TimeSpan elapsed = Stopwatch.GetElapsedTime(startTime);
        _logger.LogDebug("Signature pushed: {Digest} in {Elapsed}", signatureDescriptor.Digest, elapsed);

        return signatureDescriptor.Digest;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ReferrerInfo>> GetReferrersAsync(
        string reference,
        CancellationToken cancellationToken,
        bool isDryRun = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        IReadOnlyList<ReferrerInfo> referrers = isDryRun ? []
            : await GetReferrersImplAsync(reference, cancellationToken);

        _logger.LogInformation(
            "{Reference} has {Count} referrer(s) (DryRun={DryRun})",
            reference, referrers.Count, isDryRun);

        return referrers;
    }

    private async Task<IReadOnlyList<ReferrerInfo>> GetReferrersImplAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        Repository repository = CreateRepository(reference);
        Reference parsedRef = Reference.Parse(reference);

        // Fetching referrers only reads the subject's digest, so resolving a digest reference would be a wasted
        // request.
        Descriptor subjectDescriptor = reference.Contains('@')
            ? new Descriptor { MediaType = string.Empty, Digest = parsedRef.Digest }
            : await repository.ResolveAsync(reference, cancellationToken);

        List<ReferrerInfo> referrers = [];

        await foreach (Descriptor referrer in repository.FetchReferrersAsync(subjectDescriptor, cancellationToken))
        {
            string referrerReference = $"{parsedRef.Registry}/{parsedRef.Repository}@{referrer.Digest}";
            referrers.Add(new ReferrerInfo(referrerReference, referrer.ArtifactType)
            {
                Annotations = referrer.Annotations as IReadOnlyDictionary<string, string>
                    ?? referrer.Annotations?.AsReadOnly()
            });
            _logger.LogDebug("Found referrer: {Referrer} (artifactType={ArtifactType})", referrerReference, referrer.ArtifactType);
        }

        return referrers;
    }

    /// <inheritdoc/>
    public async Task<string> AttachArtifactAsync(
        string reference,
        string artifactType,
        IDictionary<string, string> annotations,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactType);
        ArgumentNullException.ThrowIfNull(annotations);

        long startTime = Stopwatch.GetTimestamp();
        Repository repository = CreateRepository(reference);
        Descriptor subjectDescriptor = await repository.ResolveAsync(reference, cancellationToken);
        await EnsureEmptyBlobPushedAsync(repository, cancellationToken);

        PackManifestOptions options = new()
        {
            ManifestAnnotations = annotations,
            Subject = subjectDescriptor,
            Config = Descriptor.Empty
        };

        Descriptor artifactDescriptor =
            await _pushArtifactRetryPipeline.ExecuteAsync(
                async ct => await Packer.PackManifestAsync(
                    pusher: repository,
                    version: Packer.ManifestVersion.Version1_1,
                    artifactType: artifactType,
                    options: options,
                    ct),
                cancellationToken);

        TimeSpan elapsed = Stopwatch.GetElapsedTime(startTime);
        _logger.LogDebug(
            "Attached artifact to {Reference}: digest={Digest}, artifactType={ArtifactType}, annotations={Annotations}, elapsed={Elapsed}",
            reference, artifactDescriptor.Digest, artifactType, annotations, elapsed);

        return artifactDescriptor.Digest;
    }

    /// <summary>
    /// Pushes the OCI empty blob to the repository, normally once per service instance. Concurrent first calls may
    /// both push it, which is harmless. Artifact manifests use it as their config, and ORAS would otherwise upload it
    /// again for every manifest it packs.
    /// </summary>
    private async Task EnsureEmptyBlobPushedAsync(Repository repository, CancellationToken cancellationToken)
    {
        Reference repositoryRef = repository.Options.Reference;
        string repositoryKey = $"{repositoryRef.Registry}/{repositoryRef.Repository}";

        if (_repositoriesWithEmptyBlob.ContainsKey(repositoryKey))
        {
            return;
        }

        _logger.LogDebug("Pushing empty blob to {Repository}", repositoryKey);
        using MemoryStream content = new("{}"u8.ToArray());
        await repository.PushAsync(Descriptor.Empty, content, cancellationToken);

        _repositoriesWithEmptyBlob.TryAdd(repositoryKey, 0);
    }

    /// <summary>
    /// Creates an authenticated ORAS repository client for the given reference.
    /// </summary>
    /// <param name="reference">Full registry reference (e.g., "registry.io/repo:tag").</param>
    private Repository CreateRepository(string reference)
    {
        _logger.LogTrace("Creating ORAS repository for: {Reference}", reference);
        Reference parsedRef = Reference.Parse(reference);
        _logger.LogTrace(
            "Parsed reference: Registry={Registry}, Repository={Repository}, Reference={ContentReference}",
            parsedRef.Registry, parsedRef.Repository, parsedRef.ContentReference);

        HttpClient httpClient = _httpClientFactory.CreateClient(nameof(OrasDotNetService));
        Client authClient = new(httpClient, _credentialProvider, _orasCache);

        RepositoryOptions repositoryOptions = new()
        {
            Reference = parsedRef,
            Client = authClient,
            PlainHttp = IsLoopbackRegistry(parsedRef.Registry)
        };

        Repository repository = new(repositoryOptions);
        return repository;
    }

    private static bool IsLoopbackRegistry(string registry) =>
        Uri.TryCreate($"http://{registry}", UriKind.Absolute, out Uri? registryUri)
        && registryUri.IsLoopback;

    private static ResiliencePipeline CreatePushRetryPipeline(ILogger<OrasDotNetService> logger, string artifactKind) =>
        new ResiliencePipelineBuilder()
            .AddRetry(
                new RetryStrategyOptions
                {
                    ShouldHandle = new PredicateBuilder().Handle<TimeoutRejectedException>(),
                    MaxRetryAttempts = PushMaxRetryAttempts,
                    BackoffType = DelayBackoffType.Exponential,
                    Delay = TimeSpan.FromSeconds(3),
                    UseJitter = true,
                    OnRetry = args =>
                    {
                        logger.LogWarning(
                            args.Outcome.Exception,
                            "Retrying {ArtifactKind} push in {RetryDelay} (Attempt {RetryAttempt} of {MaxRetryAttempts})",
                            artifactKind,
                            args.RetryDelay,
                            args.AttemptNumber + 1,
                            PushMaxRetryAttempts
                        );
                        return default;
                    },
                }
            )
            .Build();
}

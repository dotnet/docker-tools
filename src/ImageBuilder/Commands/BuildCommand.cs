// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Azure.Core;
using Microsoft.DotNet.ImageBuilder.Models.Image;
using Microsoft.DotNet.ImageBuilder.ViewModel;
using Newtonsoft.Json;

namespace Microsoft.DotNet.ImageBuilder.Commands;

public class BuildCommand : ManifestCommand<BuildOptions>
{
    private readonly DockerServiceCache _dockerService;
    private readonly ILogger<BuildCommand> _logger;
    private readonly IGitService _gitService;
    private readonly ICopyImageService _copyImageService;
    private readonly Lazy<IManifestService> _manifestService;
    private readonly IRegistryCredentialsProvider _registryCredentialsProvider;
    private readonly IAzureTokenCredentialProvider _tokenCredentialProvider;
    private readonly IImageCacheService _imageCacheService;
    private readonly ImageDigestCache _imageDigestCache;
    private readonly HashSet<string> _processedTagNames = [with(StringComparer.Ordinal)];
    private readonly HashSet<PlatformData> _builtPlatforms = [];
    private readonly Lazy<ImageNameResolverForBuild> _imageNameResolver;
    private readonly Lazy<string> _storageAccountToken;

    /// <summary>
    /// Maps a source digest from the image info file to the corresponding digest in the copied location for image caching.
    /// This is specifically needed to support shared Dockerfile scenarios.
    /// </summary>
    private readonly Dictionary<string, string> _sourceDigestCopyLocationMapping = [];
    private const string SavedImagesFileName = "images.tar";
    private const string SavedDigestsFileName = "digests.json";

    private readonly Dictionary<string, string> _parentDigestsFromOtherLegs = [];

    private ImageArtifactDetails? _imageArtifactDetails;

    public BuildCommand(
        IManifestJsonService manifestJsonService,
        IDockerService dockerService,
        ILogger<BuildCommand> logger,
        IGitService gitService,
        ICopyImageService copyImageService,
        IManifestServiceFactory manifestServiceFactory,
        IRegistryCredentialsProvider registryCredentialsProvider,
        IAzureTokenCredentialProvider tokenCredentialProvider,
        IImageCacheService imageCacheService) : base(manifestJsonService)
    {
        _dockerService = new DockerServiceCache(dockerService ?? throw new ArgumentNullException(nameof(dockerService)));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _gitService = gitService ?? throw new ArgumentNullException(nameof(gitService));
        _copyImageService = copyImageService ?? throw new ArgumentNullException(nameof(copyImageService));
        _registryCredentialsProvider = registryCredentialsProvider ?? throw new ArgumentNullException(nameof(registryCredentialsProvider));
        _tokenCredentialProvider = tokenCredentialProvider ?? throw new ArgumentNullException(nameof(tokenCredentialProvider));
        _imageCacheService = imageCacheService ?? throw new ArgumentNullException(nameof(imageCacheService));

        // Lazily create services which need access to options
        ArgumentNullException.ThrowIfNull(manifestServiceFactory);
        _manifestService = new Lazy<IManifestService>(() =>
            manifestServiceFactory.Create(Options.CredentialsOptions));
        _imageDigestCache = new ImageDigestCache(_manifestService);

        _imageNameResolver = new Lazy<ImageNameResolverForBuild>(() =>
            new ImageNameResolverForBuild(
                Options.BaseImageOverrideOptions,
                Manifest,
                Options.RepoPrefix,
                Options.SourceRepoPrefix));

        _storageAccountToken = new Lazy<string>(() =>
        {
            AccessToken tokenObject = _tokenCredentialProvider.GetToken(
                Options.StorageServiceConnection,
                AzureScopes.StorageAccount);

            return tokenObject.Token;
        });
    }

    protected override string Description => "Builds Dockerfiles";

    public override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        Options.BaseImageOverrideOptions.Validate();

        if (Options.ImageInfoOutputPath != null)
        {
            _imageArtifactDetails = new ImageArtifactDetails();
        }

        await ExecuteWithDockerCredentialsAsync(PullBaseImagesAsync, cancellationToken);
        await ExecuteWithDockerCredentialsAsync(LoadParentImagesAsync, cancellationToken);
        await BuildImagesAsync(cancellationToken);

        if (_processedTagNames.Count > 0 || _imageCacheService.HasAnyCachedPlatforms)
        {
            // Log in again to refresh token as it may have expired from a long build
            await ExecuteWithDockerCredentialsAsync(async ct =>
                {
                    PushImages(ct);
                    await PublishImageInfoAsync(ct);
                },
                cancellationToken);
        }

        WriteBuildSummary();
        WriteBuiltImagesToOutputVar();
        SaveBuiltImages(cancellationToken);
    }

    private async Task ExecuteWithDockerCredentialsAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        await _registryCredentialsProvider.ExecuteWithCredentialsAsync(
            isDryRun: Options.IsDryRun,
            action: action,
            credentialsOptions: Options.CredentialsOptions,
            registryName: Manifest.Registry,
            cancellationToken);
    }

    private async Task ExecuteWithDockerCredentialsAsync(Action<CancellationToken> action, CancellationToken cancellationToken)
    {
        await _registryCredentialsProvider.ExecuteWithCredentialsAsync(
            isDryRun: Options.IsDryRun,
            action: action,
            credentialsOptions: Options.CredentialsOptions,
            registryName: Manifest.Registry,
            cancellationToken);
    }

    private void WriteBuiltImagesToOutputVar()
    {
        if (!string.IsNullOrEmpty(Options.OutputVariableName))
        {
            IEnumerable<string> builtDigests = _builtPlatforms
                .Select(platform => DockerHelper.GetDigestString(platform.PlatformInfo!.RepoName, DockerHelper.GetDigestSha(platform.Digest)))
                .Distinct();
            _logger.LogInformation(
                "{PipelineCommand}",
                PipelineHelper.FormatOutputVariable(
                    Options.OutputVariableName,
                    string.Join(',', builtDigests)));
        }
    }

    private async Task PublishImageInfoAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(Options.ImageInfoOutputPath))
        {
            return;
        }

        if (string.IsNullOrEmpty(Options.SourceRepoUrl))
        {
            throw new InvalidOperationException("Source repo URL must be provided when outputting to an image info file.");
        }

        Dictionary<string, PlatformData> platformDataByTag = [];
        foreach (PlatformData platformData in GetProcessedPlatforms())
        {
            if (platformData.PlatformInfo is not null)
            {
                foreach (TagInfo tag in platformData.PlatformInfo.Tags)
                {
                    platformDataByTag.Add(tag.FullyQualifiedName, platformData);
                }
            }
        }

        IEnumerable<PlatformData> processedPlatforms = GetProcessedPlatforms();
        List<PlatformData> platformsWithNoPushTags = [];

        foreach (PlatformData platform in processedPlatforms)
        {
            IEnumerable<TagInfo> pushTags = platform.PlatformInfo?.Tags ?? [];

            foreach (TagInfo tag in pushTags)
            {
                if (Options.IsPushEnabled)
                {
                    await SetPlatformDataDigestAsync(platform, tag.FullyQualifiedName, cancellationToken);
                    SetPlatformDataBaseDigest(platform, platformDataByTag);
                    await SetPlatformDataLayersAsync(platform, tag.FullyQualifiedName, cancellationToken);
                }

                SetPlatformDataCreatedDate(platform, tag.FullyQualifiedName, cancellationToken);
            }

            if (!pushTags.Any())
            {
                platformsWithNoPushTags.Add(platform);
            }

            platform.CommitUrl = _gitService.GetDockerfileCommitUrl(platform.PlatformInfo, Options.SourceRepoUrl);
        }

        // Some platforms do not have concrete tags. In such cases, they must be duplicates of a platform in a different
        // image which does have a concrete tag. For these platforms that do not have concrete tags, we are unable to
        // lookup digest/created info based on their tag. Instead, we find the matching platform which does have that info
        // set (as a result of having a concrete tag) and copy its values.
        foreach (PlatformData platform in platformsWithNoPushTags)
        {
            PlatformData matchingBuiltPlatform = processedPlatforms.First(builtPlatform =>
                (builtPlatform.PlatformInfo?.Tags ?? []).Any() &&
                platform.ImageInfo is not null &&
                platform.PlatformInfo is not null &&
                builtPlatform.ImageInfo is not null &&
                builtPlatform.PlatformInfo is not null &&
                PlatformInfo.AreMatchingPlatforms(platform.ImageInfo, platform.PlatformInfo, builtPlatform.ImageInfo, builtPlatform.PlatformInfo));

            platform.Digest = matchingBuiltPlatform.Digest;
            platform.Created = matchingBuiltPlatform.Created;
        }

        string imageInfoString = JsonHelper.SerializeObject(_imageArtifactDetails);
        File.WriteAllText(Options.ImageInfoOutputPath, imageInfoString);
    }

    private void SetPlatformDataCreatedDate(PlatformData platform, string tag, CancellationToken cancellationToken)
    {
        DateTime createdDate = _dockerService.GetCreatedDate(tag, Options.IsDryRun, cancellationToken).ToUniversalTime();
        if (platform.Created != default && platform.Created != createdDate)
        {
            // All of the tags associated with the platform should have the same Created date
            throw new InvalidOperationException(
                $"Tag '{tag}' has a Created date that differs from the corresponding image's Created date value of '{platform.Created}'.");
        }

        platform.Created = createdDate;
    }

    private void SetPlatformDataBaseDigest(PlatformData platform, Dictionary<string, PlatformData> platformDataByTag)
    {
        string? baseImageDigest = platform.BaseImageDigest;
        if (platform.BaseImageDigest is null && platform.PlatformInfo?.FinalStageFromImage is not null)
        {
            if (platformDataByTag.TryGetValue(platform.PlatformInfo.FinalStageFromImage, out PlatformData? basePlatformData))
            {
                if (basePlatformData.Digest == null)
                {
                    throw new InvalidOperationException($"Digest for platform '{basePlatformData.GetIdentifier()}' has not been calculated yet.");
                }

                baseImageDigest = basePlatformData.Digest;
            }
            else
            {
                // A parent built by another leg (split dependency graph) has no platform data here.
                baseImageDigest = _parentDigestsFromOtherLegs.TryGetValue(platform.PlatformInfo.FinalStageFromImage, out string? parentDigest)
                    ? parentDigest
                    : throw new InvalidOperationException(
                        $"Unable to find platform data for tag '{platform.PlatformInfo.FinalStageFromImage}'. " +
                        "It's likely that the platforms are not ordered according to dependency.");
            }
        }

        if (platform.PlatformInfo?.FinalStageFromImage is not null && baseImageDigest is not null)
        {
            baseImageDigest = DockerHelper.GetDigestString(
                DockerHelper.GetRepo(_imageNameResolver.Value.GetFromImagePublicTag(platform.PlatformInfo.FinalStageFromImage)),
                DockerHelper.GetDigestSha(baseImageDigest));
        }

        platform.BaseImageDigest = baseImageDigest;
    }

    private async Task SetPlatformDataLayersAsync(PlatformData platform, string tag, CancellationToken cancellationToken)
    {
        if (platform.Layers == null || platform.Layers.Count == 0)
        {
            platform.Layers = (await _manifestService.Value.GetImageLayersAsync(tag, Options.IsDryRun, cancellationToken)).ToList();
        }
    }

    private async Task SetPlatformDataDigestAsync(PlatformData platform, string tag, CancellationToken cancellationToken)
    {
        // The digest of an image that is pushed to ACR is guaranteed to be the same when transferred to MCR.
        string? digest = await _imageDigestCache.GetLocalImageDigestAsync(tag, Options.IsDryRun, cancellationToken);
        if (digest is not null && platform.PlatformInfo is not null)
        {
            digest = DockerHelper.GetDigestString(platform.PlatformInfo.FullRepoModelName, DockerHelper.GetDigestSha(digest));
        }

        if (!string.IsNullOrEmpty(platform.Digest) && platform.Digest != digest)
        {
            // Pushing the same image with different tags should result in the same digest being output
            throw new InvalidOperationException(
                $"Tag '{tag}' was pushed with a resulting digest value that differs from the corresponding image's digest value." +
                Environment.NewLine +
                $"\tDigest value from image info: {platform.Digest}{Environment.NewLine}" +
                $"\tDigest value retrieved from query: {digest}");
        }

        if (digest is null)
        {
            throw new InvalidOperationException($"Unable to retrieve digest for Dockerfile '{platform.Dockerfile}'.");
        }

        platform.Digest = digest;
    }

    private async Task BuildImagesAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("BUILDING IMAGES");

        ImageArtifactDetails? srcImageArtifactDetails = null;
        if (Options.ImageInfoSourcePath != null)
        {
            srcImageArtifactDetails = ImageInfoHelper.LoadFromFile(Options.ImageInfoSourcePath, Manifest, skipManifestValidation: true);
        }

        foreach (RepoInfo repoInfo in Manifest.FilteredRepos)
        {
            RepoData repoData = CreateRepoData(repoInfo);
            RepoData? srcRepoData = srcImageArtifactDetails?.Repos.FirstOrDefault(srcRepo => srcRepo.Repo == repoInfo.Name);

            foreach (ImageInfo image in repoInfo.FilteredImages)
            {
                ImageData imageData = CreateImageData(image);
                repoData.Images.Add(imageData);

                ImageData? srcImageData = srcRepoData?.Images.FirstOrDefault(srcImage => srcImage.ManifestImage == image);

                foreach (PlatformInfo platform in image.FilteredPlatforms)
                {
                    // Tag the built images with the shared tags as well as the platform tags.
                    // Some tests and image FROM instructions depend on these tags.

                    List<TagInfo> allTagInfos = platform.Tags
                        .Concat(image.SharedTags)
                        .ToList();

                    PlatformData platformData = CreatePlatformData(image, platform);
                    imageData.Platforms.Add(platformData);

                    bool isCachedImage = false;
                    if (!Options.NoCache)
                    {
                        ImageCacheResult cacheResult = await _imageCacheService.CheckForCachedImageAsync(
                            srcImageData,
                            platformData,
                            _imageDigestCache,
                            _imageNameResolver.Value,
                            sourceRepoUrl: Options.SourceRepoUrl,
                            isLocalBaseImageExpected: true,
                            isDryRun: Options.IsDryRun,
                            cancellationToken);

                        if (cacheResult.State.HasFlag(ImageCacheState.Cached))
                        {
                            isCachedImage = true;

                            CopyPlatformDataFromCachedPlatform(platformData, cacheResult.Platform!);
                            platformData.IsUnchanged = cacheResult.State != ImageCacheState.CachedWithMissingTags;

                            await OnCacheHitAsync(
                                repoInfo,
                                allTagInfos,
                                pullImage: cacheResult.IsNewCacheHit,
                                cacheResult.Platform!.Digest,
                                cancellationToken);
                        }
                    }

                    if (!isCachedImage)
                    {
                        List<string> allTags = GetStagingTagNames(allTagInfos);
                        _processedTagNames.UnionWith(allTags);

                        BuildImage(platform, allTags, cancellationToken);
                        _builtPlatforms.Add(platformData);

                        if (Options.IsPushEnabled && platform.FinalStageFromImage is not null)
                        {
                            platformData.BaseImageDigest =
                               await _imageDigestCache.GetLocalImageDigestAsync(
                                   _imageNameResolver.Value.GetFromImageLocalTag(platform.FinalStageFromImage),
                                   Options.IsDryRun,
                                   cancellationToken);
                        }
                    }
                }
            }

            if (repoData?.Images.Count > 0)
            {
                _imageArtifactDetails?.Repos.Add(repoData);
            }
        }
    }

    private static void CopyPlatformDataFromCachedPlatform(PlatformData dstPlatform, PlatformData srcPlatform)
    {
        // When a cache hit occurs for a Dockerfile, we want to transfer some of the metadata about the previously
        // published image so we don't need to recalculate it again.
        dstPlatform.BaseImageDigest = srcPlatform.BaseImageDigest;
        dstPlatform.Layers = [.. srcPlatform.Layers];
    }

    private static RepoData CreateRepoData(RepoInfo repoInfo) =>
        new RepoData
        {
            Repo = repoInfo.Name
        };

    private static PlatformData CreatePlatformData(ImageInfo image, PlatformInfo platform)
    {
        PlatformData platformData = PlatformData.FromPlatformInfo(platform, image);
        platformData.SimpleTags = platform.Tags
            .Select(tag => tag.Name)
            .OrderBy(name => name)
            .ToList();

        return platformData;
    }

    private static ImageData CreateImageData(ImageInfo image)
    {
        ImageData imageData =
            new ImageData
            {
                ProductVersion = image.ProductVersion,
                SyndicatedRepo = image.SyndicatedRepo
            };

        if (image.SharedTags.Any())
        {
            imageData.Manifest = new ManifestData
            {
                SharedTags = image.SharedTags
                    .Select(tag => tag.Name)
                    .ToList()
            };
        }

        return imageData;
    }

    private void ValidatePlatformIsCompatibleWithBaseImage(PlatformInfo platform, CancellationToken cancellationToken)
    {
        if (platform.FinalStageFromImage is null || Options.SkipPlatformCheck)
        {
            return;
        }

        string baseImageTag = _imageNameResolver.Value.GetFromImageLocalTag(platform.FinalStageFromImage);

        // Base image should already be pulled or built so it's ok to inspect it
        (Models.Manifest.Architecture baseImageArch, string? baseImageVariant) =
            _dockerService.GetImageArch(baseImageTag, Options.IsDryRun, cancellationToken);

        // The containerd/platforms library treats default variants as implicit. Its normalizeArch
        // function maps arm/"" to arm/v7, arm64/v8 to arm64/"", and amd64/v1 to amd64/"". Its
        // Parse function then strips v7 back off for arm (the canonical form omits the default).
        // The matcher.Match normalizes both sides before comparing, so arm/"" and arm/v7 always
        // match, as do arm64/"" and arm64/v8.
        // See https://github.com/containerd/containerd/blob/d1d9d07f1960f7f3648298e44963a263eac87fa5/vendor/github.com/containerd/platforms/platforms.go
        //
        // Image producers (buildkit, umoci/rockcraft) may omit the default variant from the OCI
        // image config, which is valid per the OCI spec (variant is OPTIONAL). We mirror
        // containerd's equivalence here so that our validation doesn't reject these images.
        // See https://github.com/moby/buildkit/issues/4039
        bool skipVariantCheck =
            (platform.Model.Architecture == Models.Manifest.Architecture.ARM64
                && baseImageArch == Models.Manifest.Architecture.ARM64
                && (platform.Model.Variant == "v8" || string.IsNullOrEmpty(platform.Model.Variant))
                    && (baseImageVariant == "v8" || string.IsNullOrEmpty(baseImageVariant)))
            || (platform.Model.Architecture == Models.Manifest.Architecture.ARM
                && baseImageArch == Models.Manifest.Architecture.ARM
                && (platform.Model.Variant == "v7" || string.IsNullOrEmpty(platform.Model.Variant))
                    && (baseImageVariant == "v7" || string.IsNullOrEmpty(baseImageVariant)));

        if (platform.Model.Architecture != baseImageArch || (!skipVariantCheck && platform.Model.Variant != baseImageVariant))
        {
            throw new InvalidOperationException(
                $"Platform '{platform.DockerfilePathRelativeToManifest}' is configured with an architecture that is not compatible with " +
                $"the base image '{baseImageTag}':" + Environment.NewLine +
                "Manifest platform:" + Environment.NewLine +
                    $"\tArchitecture: {platform.Model.Architecture}" + Environment.NewLine +
                    $"\tVariant: {platform.Model.Variant}" + Environment.NewLine +
                "Base image:" + Environment.NewLine +
                    $"\tArchitecture: {baseImageArch}" + Environment.NewLine +
                    $"\tVariant: {baseImageVariant}");
        }
    }

    private void BuildImage(PlatformInfo platform, IEnumerable<string> allTags, CancellationToken cancellationToken)
    {
        ValidatePlatformIsCompatibleWithBaseImage(platform, cancellationToken);

        bool createdPrivateDockerfile = UpdateDockerfileFromCommands(platform, out string dockerfilePath);

        try
        {
            BuildSecretMode buildSecretMode = platform.IsWindows
                ? BuildSecretMode.BuildArgs
                : BuildSecretMode.SecretMounts;

            string? buildOutput = _dockerService.BuildImage(
                dockerfilePath,
                platform.BuildContextPath,
                platform.PlatformLabel,
                allTags,
                GetBuildArgs(platform),
                GetBuildSecrets(),
                buildSecretMode,
                GetDockerBuildOptions(),
                Options.IsRetryEnabled,
                Options.IsDryRun,
                cancellationToken);

            // Print image size
            string? firstTag = allTags.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            if (firstTag is not null)
            {
                long size = _dockerService.GetImageSize(firstTag, Options.IsDryRun, cancellationToken);
                _logger.LogInformation("Image size (on disk): {ImageSize} bytes", size);
            }

            if (!Options.IsSkipPullingEnabled && !Options.IsDryRun && buildOutput?.Contains("Pulling from") == true)
            {
                throw new InvalidOperationException(
                    "Build resulted in a base image being pulled. All image pulls should be done as a pre-build step. " +
                    "Any other image that's not accounted for means there's some kind of mistake in how things are " +
                    "configured or a bug in the code.");
            }
        }
        finally
        {
            if (createdPrivateDockerfile)
            {
                File.Delete(dockerfilePath);
            }
        }
    }

    /// <summary>
    /// Gets all the necessary Docker build arguments for the specified platform.
    /// </summary>
    /// <remarks>
    /// Platform build args (from the manifest) take precedence over any build args specified via the command line.
    /// </remarks>
    /// <param name="platform">The platform to get build args for.</param>
    /// <returns>Dictionary of all build args to use. Translates to <c>--build-arg key=value</c></returns>
    private Dictionary<string, string?> GetBuildArgs(PlatformInfo platform)
    {
        Dictionary<string, string?> buildArgs = [];

        foreach (KeyValuePair<string, string> kvp in Options.BuildArgs)
        {
            buildArgs[kvp.Key] = kvp.Value;
        }

        foreach (KeyValuePair<string, string?> kvp in platform.BuildArgs)
        {
            buildArgs[kvp.Key] = kvp.Value;
        }

        return buildArgs;
    }

    private Dictionary<string, string> GetBuildSecrets() =>
        Options.Internal
            ? new Dictionary<string, string> { ["ACCESSTOKEN"] = _storageAccountToken.Value }
            : [];

    private IEnumerable<string> GetDockerBuildOptions() =>
        Options.DockerBuildOptions.Where(option => !string.IsNullOrWhiteSpace(option));

    private async Task OnCacheHitAsync(
        RepoInfo repo,
        IEnumerable<TagInfo> tagInfos,
        bool pullImage,
        string sourceDigest,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("CACHE HIT");

        // When a cache hit occurs on an image, we copy the image from its source location (e.g. mcr.microsoft.com) to its
        // destination location (e.g. staging repo in ACR). Copying only occurs if push is enabled since it will result in
        // a write operation on the registry and is essentially a push. We then pull the image by its digest. If push is enabled
        // and the image was copied, we pull from the destination of the copy; otherwise, we pull directly from the source.
        // The pulled image is then tagged with the same tags it would be tagged with had it been built locally. This allows
        // dependent Dockerfiles that reference those tags to seamlessly consume the pulled image.

        List<string> tagNames = GetStagingTagNames(tagInfos);
        string copiedSourceDigest = sourceDigest;
        if (Options.IsPushEnabled)
        {
            copiedSourceDigest = await CopyCachedImage(tagNames, sourceDigest, cancellationToken);
        }

        // Pull the image instead of building it
        if (pullImage)
        {
            await ExecuteWithDockerCredentialsAsync(ct =>
                {
                    // Don't need to provide the platform because we're pulling by digest. No need to worry about multi-arch tags.
                    _dockerService.PullImage(copiedSourceDigest, null, Options.IsDryRun, ct);
                    _sourceDigestCopyLocationMapping[sourceDigest] = copiedSourceDigest;
                },
                cancellationToken);
        }

        // Tag the image as if it were locally built so that subsequent built images can reference it
        if (!_sourceDigestCopyLocationMapping.TryGetValue(sourceDigest, out string? resolvedSourceDigest))
        {
            throw new InvalidOperationException("Digest should be mapped by this point");
        }

        foreach (string tagName in tagNames)
        {
            _dockerService.CreateTag(resolvedSourceDigest, tagName, Options.IsDryRun, cancellationToken);
        }

        foreach (TagInfo tagInfo in tagInfos)
        {
            // Rewrite the digest to match the repo of the tags being associated with it. This is necessary
            // in order to handle scenarios where shared Dockerfiles are being used across different repositories.
            // In that scenario, the digest that is retrieved will be based on the repo of the first repository
            // encountered. For subsequent cache hits on different repositories, we need to prepopulate the digest
            // cache with a digest value that would correspond to that repository, not the original repository.
            string newDigest = DockerHelper.GetImageName(
                Manifest.Model.Registry, repo.Model.Name, digest: DockerHelper.GetDigestSha(resolvedSourceDigest));

            // Populate the digest cache with the known digest value for the tags assigned to the image.
            // This is needed in order to prevent a call to the manifest tool to get the digest for these tags
            // because they haven't yet been pushed to staging by that time.
            _imageDigestCache.AddDigest(tagInfo.FullyQualifiedName, newDigest);
        }
    }

    private async Task<string> CopyCachedImage(IEnumerable<string> tagNames, string sourceDigest, CancellationToken cancellationToken)
    {
        string[] destTags = tagNames
                            .Select(DockerHelper.TrimRegistry)
                            .ToArray();

        string? srcRegistry = DockerHelper.GetRegistry(sourceDigest);

        await _copyImageService.ImportImageAsync(
            destTagNames: destTags,
            destAcrName: Manifest.Registry,
            srcTagName: DockerHelper.TrimRegistry(sourceDigest, srcRegistry),
            copyReferrers: true,
            srcRegistryName: srcRegistry,
            sourceCredentials: null,
            isDryRun: Options.IsDryRun,
            cancellationToken: cancellationToken);

        // Redefine the source digest to be from the destination of the copy, not the source. The canonical scenario
        // here is to copy the cached image from MCR to the staging location in an ACR. This allows test jobs to always pull
        // from that staging location, not knowing whether it ended up there as a built image or a cached image.
        string destRepo = DockerHelper.GetRepo(DockerHelper.GetRepo(destTags.First()));
        sourceDigest = DockerHelper.GetImageName(Manifest.Registry, destRepo, digest: DockerHelper.GetDigestSha(sourceDigest));
        return sourceDigest;
    }

    private async Task PullBaseImagesAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("PULLING LATEST BASE IMAGES");

        if (Options.IsSkipPullingEnabled)
        {
            _logger.LogInformation("No external base images to pull");
            return;
        }

        HashSet<string> pulledTags = [];
        HashSet<string> externalFromImages = [];
        foreach (PlatformInfo platform in Manifest.GetFilteredPlatforms())
        {
            IEnumerable<string> platformExternalFromImages = platform.ExternalFromImages.Distinct();
            externalFromImages.UnionWith(platformExternalFromImages);

            IEnumerable<string> tagsToPull =
                platformExternalFromImages.Select(_imageNameResolver.Value.GetFromImagePullTag);
            foreach (string pullTag in tagsToPull)
            {
                if (pulledTags.Add(pullTag))
                {
                    // Pull the image, specifying its platform to ensure we get the necessary image in the case of
                    // a multi-arch tag.
                    _dockerService.PullImage(pullTag, platform.PlatformLabel, Options.IsDryRun, cancellationToken);
                }
            }
        }

        if (pulledTags.Count <= 0)
        {
            _logger.LogInformation("No external base images to pull");
            return;
        }

        IEnumerable<string> finalStageExternalFromImages =
            Manifest.GetFilteredPlatforms()
                .Where(platform =>
                    platform.FinalStageFromImage is not null &&
                    !platform.IsInternalFromImage(platform.FinalStageFromImage))
                .Select(platform =>
                    _imageNameResolver.Value.GetFromImagePullTag(platform.FinalStageFromImage!))
                .Distinct();

        if (!finalStageExternalFromImages.IsSubsetOf(pulledTags))
        {
            throw new InvalidOperationException(
                "The following tags are identified as final stage tags but were not pulled:" +
                Environment.NewLine +
                string.Join(", ", finalStageExternalFromImages.Except(pulledTags).ToArray()));
        }

        await Parallel.ForEachAsync(
            finalStageExternalFromImages,
            cancellationToken,
            async (fromImage, ct) =>
            // Ensure the digest of the pulled image is retrieved right away after pulling so it's available in
            // the DockerServiceCache for later use.  The longer we wait to get the digest after pulling, the
            // greater chance the tag could be updated resulting in a different digest returned than what was
            // originally pulled.
            await _imageDigestCache.GetLocalImageDigestAsync(fromImage, Options.IsDryRun, ct));

        // Tag the images that were pulled from the mirror as they are referenced in the Dockerfiles
        Parallel.ForEach(externalFromImages, fromImage =>
        {
            string pullTag = _imageNameResolver.Value.GetFromImagePullTag(fromImage);
            if (pullTag != fromImage)
            {
                _dockerService.CreateTag(pullTag, fromImage, Options.IsDryRun, cancellationToken);
            }
        });
    }

    /// <summary>
    /// Provides the internal FROM images that none of the Dockerfiles being built here produce. With a split dependency
    /// graph matrix, the parent leg of the same run saved the images it built (see <see cref="SaveBuiltImages"/>); they
    /// are loaded so that FROM resolves to them. Parents the parent leg didn't rebuild are unchanged from the published
    /// images and are pulled.
    /// </summary>
    private async Task LoadParentImagesAsync(CancellationToken cancellationToken)
    {
        if (Options.ParentImagesPath is null)
        {
            return;
        }

        string imagesPath = Path.Combine(Options.ParentImagesPath, SavedImagesFileName);
        if (File.Exists(imagesPath))
        {
            _logger.LogInformation("LOADING IMAGES BUILT BY THE PARENT LEG");
            _dockerService.LoadImages(imagesPath, Options.IsDryRun, cancellationToken);
        }

        string digestsPath = Path.Combine(Options.ParentImagesPath, SavedDigestsFileName);
        Dictionary<string, string> savedDigests = File.Exists(digestsPath)
            ? JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(digestsPath)) ?? []
            : [];

        HashSet<string> producedTags = Manifest.GetFilteredImages()
            .SelectMany(image => image.FilteredPlatforms.SelectMany(platform => platform.Tags).Concat(image.SharedTags))
            .Select(tag => tag.FullyQualifiedName)
            .ToHashSet(StringComparer.Ordinal);

        List<(string FromImage, string PlatformLabel)> parents = Manifest.GetFilteredPlatforms()
            .SelectMany(platform => platform.InternalFromImages.Select(fromImage => (fromImage, platform.PlatformLabel)))
            .Where(parent => !producedTags.Contains(parent.fromImage))
            .DistinctBy(parent => parent.fromImage)
            .ToList();

        foreach ((string fromImage, string platformLabel) in parents)
        {
            if (!_dockerService.LocalImageExists(fromImage, Options.IsDryRun, cancellationToken) && !Options.IsSkipPullingEnabled)
            {
                _logger.LogInformation("Pulling '{FromImage}', which the parent leg didn't rebuild", fromImage);
                _dockerService.PullImage(fromImage, platformLabel, Options.IsDryRun, cancellationToken);
            }

            string? digest = savedDigests.TryGetValue(fromImage, out string? savedDigest)
                ? savedDigest
                : await _imageDigestCache.GetLocalImageDigestAsync(fromImage, Options.IsDryRun, cancellationToken);
            if (digest is not null)
            {
                _parentDigestsFromOtherLegs[fromImage] = digest;
            }
        }
    }

    /// <summary>
    /// Saves the images built here, and their digests when they were pushed, for the dependent legs of a split dependency
    /// graph. Loaded images have no registry digests, so the digests are saved separately.
    /// </summary>
    private void SaveBuiltImages(CancellationToken cancellationToken)
    {
        if (Options.SaveBuiltImagesPath is null)
        {
            return;
        }

        Directory.CreateDirectory(Options.SaveBuiltImagesPath);

        Dictionary<string, string> digests = _builtPlatforms
            .Where(platform => platform.Digest is not null && platform.PlatformInfo is not null)
            .SelectMany(platform => platform.PlatformInfo!.Tags.Select(tag => (Tag: tag.FullyQualifiedName, Digest: platform.Digest!)))
            .DistinctBy(entry => entry.Tag)
            .ToDictionary(entry => entry.Tag, entry => entry.Digest);
        File.WriteAllText(Path.Combine(Options.SaveBuiltImagesPath, SavedDigestsFileName), JsonHelper.SerializeObject(digests));

        if (_processedTagNames.Count > 0)
        {
            _logger.LogInformation("SAVING BUILT IMAGES FOR DEPENDENT LEGS");
            string imagesPath = Path.Combine(Options.SaveBuiltImagesPath, SavedImagesFileName);
            _dockerService.SaveImages(_processedTagNames, imagesPath, Options.IsDryRun, cancellationToken);

            // docker save creates the file readable only by its owner (root in the ImageBuilder container), but the
            // pipeline agent uploads it.
            if (!Options.IsDryRun && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(imagesPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
        }
    }

    private IEnumerable<PlatformData> GetProcessedPlatforms() => _imageArtifactDetails?.Repos
        .Where(repoData => repoData.Images != null)
        .SelectMany(repoData => repoData.Images)
        .SelectMany(imageData => imageData.Platforms)
        ?? [];

    private static List<string> GetStagingTagNames(IEnumerable<TagInfo> tagInfos) =>
        tagInfos.Select(tag => tag.FullyQualifiedName).Distinct(StringComparer.Ordinal).ToList();

    private void PushImages(CancellationToken cancellationToken)
    {
        if (Options.IsPushEnabled)
        {
            _logger.LogInformation("PUSHING BUILT IMAGES");

            foreach (string tagName in _processedTagNames)
            {
                _dockerService.PushImage(tagName, Options.IsDryRun, cancellationToken);
            }
        }
    }

    private bool UpdateDockerfileFromCommands(PlatformInfo platform, out string dockerfilePath)
    {
        bool updateDockerfile = false;
        dockerfilePath = platform.DockerfilePath;

        // If a repo override has been specified, update the FROM commands.
        if (platform.OverriddenFromImages.Any())
        {
            string dockerfileContents = File.ReadAllText(dockerfilePath);

            foreach (string fromImage in platform.OverriddenFromImages)
            {
                string fromRepo = DockerHelper.GetRepo(fromImage);
                RepoInfo repo = Manifest.FilteredRepos.First(r => r.FullModelName == fromRepo);
                string newFromImage = DockerHelper.ReplaceRepo(fromImage, repo.QualifiedName);
                _logger.LogInformation("Replacing FROM `{FromImage}` with `{NewFromImage}`", fromImage, newFromImage);
                Regex fromRegex = new Regex($@"FROM\s+{Regex.Escape(fromImage)}[^\s\r\n]*");
                dockerfileContents = fromRegex.Replace(dockerfileContents, $"FROM {newFromImage}");
                updateDockerfile = true;
            }

            if (updateDockerfile)
            {
                // Don't overwrite the original dockerfile - write it to a new path.
                dockerfilePath += ".temp";
                _logger.LogInformation("Writing updated Dockerfile: {DockerfilePath}", dockerfilePath);
                _logger.LogInformation("{DockerfileContents}", dockerfileContents);
                File.WriteAllText(dockerfilePath, dockerfileContents);
            }
        }

        return updateDockerfile;
    }

    private void WriteBuildSummary()
    {
        _logger.LogInformation("IMAGES BUILT");

        if (_processedTagNames.Count > 0)
        {
            foreach (string tagName in _processedTagNames)
            {
                _logger.LogInformation("{TagName}", tagName);
            }
        }
        else
        {
            _logger.LogInformation("No images built");
        }
    }
}

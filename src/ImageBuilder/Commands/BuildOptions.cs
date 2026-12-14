// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;
using Microsoft.DotNet.ImageBuilder.Configuration;

namespace Microsoft.DotNet.ImageBuilder.Commands;

public class BuildOptions : ManifestOptions, IFilterableOptions
{
    public ManifestFilterOptions FilterOptions { get; set; } = new();
    public BaseImageOverrideOptions BaseImageOverrideOptions { get; set; } = new();
    public RegistryCredentialsOptions CredentialsOptions { get; set; } = new();
    public ServiceConnection? StorageServiceConnection { get; set; }

    public bool IsPushEnabled { get; set; }
    public bool IsRetryEnabled { get; set; }
    public bool IsSkipPullingEnabled { get; set; }
    public string? SaveBuiltImagesPath { get; set; }
    public string? ParentImagesPath { get; set; }
    public string? ImageInfoOutputPath { get; set; }
    public string? ImageInfoSourcePath { get; set; }
    public string? SourceRepoUrl { get; set; }
    public bool NoCache { get; set; }
    public string? SourceRepoPrefix { get; set; }
    public IDictionary<string, string> BuildArgs { get; set; } = new Dictionary<string, string>();
    public string[] DockerBuildOptions { get; set; } = [];
    public bool SkipPlatformCheck { get; set; }
    public string? OutputVariableName { get; set; }
    public bool Internal { get; set; }

    private static readonly Option<ServiceConnection?> StorageServiceConnectionOption =
        ServiceConnectionOptionsBuilder.GetCliOption(
            "--storage-service-connection",
            "Storage account to use for internal builds.");

    private static readonly Option<bool> PushOption = new("--push")
    {
        Description = "Push built images to Docker registry"
    };

    private static readonly Option<bool> RetryOption = new("--retry")
    {
        Description = "Retry building images upon failure"
    };

    private static readonly Option<bool> SkipPullingOption = new("--skip-pulling")
    {
        Description = "Skip explicitly pulling the base images of the Dockerfiles"
    };

    private static readonly Option<string?> SaveBuiltImagesOption = new("--save-built-images")
    {
        Description = "Directory to save the built images and their digests to, for the dependent legs of a split " +
            "dependency graph"
    };

    private static readonly Option<string?> ParentImagesOption = new("--parent-images")
    {
        Description = "Directory with the images and digests saved by the parent leg of a split dependency graph " +
            "(see --save-built-images). Internal base images that aren't built by this invocation and aren't in it are pulled."
    };

    private static readonly Option<string?> ImageInfoOutputPathOption = new("--image-info-output-path")
    {
        Description = "Path to output image info"
    };

    private static readonly Option<string?> ImageInfoSourcePathOption = new("--image-info-source-path")
    {
        Description = "Path to source image info"
    };

    private static readonly Option<string?> SourceRepoOption = new("--source-repo")
    {
        Description = "Repo URL of the Dockerfile sources"
    };

    private static readonly Option<bool> NoCacheOption = new("--no-cache")
    {
        Description = "Disables build cache feature"
    };

    private static readonly Option<string?> SourceRepoPrefixOption = new("--source-repo-prefix")
    {
        Description = "Prefix to add to the external base image names when pulling them"
    };

    private static readonly Option<Dictionary<string, string>> BuildArgsOption =
        CliHelper.CreateDictionaryOption("--build-arg",
            "Build argument to pass to the Dockerfiles (<name>=<value>)");

    private static readonly Option<string[]> DockerBuildOption = new("--build-option")
    {
        Description = "Additional argument to pass directly to docker build. Repeat for multiple arguments and quote values containing spaces.",
        AllowMultipleArgumentsPerToken = true,
    };

    private static readonly Option<bool> SkipPlatformCheckOption = new("--skip-platform-check")
    {
        Description = "Skips validation that ensures the Dockerfile's base image's platform matches the manifest configuration"
    };

    private static readonly Option<string?> DigestsOutVarOption = new("--digests-out-var")
    {
        Description = "Azure DevOps variable name to use for outputting the list of built image digests"
    };

    private static readonly Option<bool> InternalOption = new("--internal")
    {
        Description = "When true, all Dockerfiles will be passed the build arg ACCESSTOKEN containing the access token "
            + "for the storage account specified by the storage-service-connection option. If used without the "
            + "option, then it will use the system's default Azure credential instead."
    };

    public override IEnumerable<Option> GetCliOptions() =>
    [
        ..base.GetCliOptions(),
        ..ManifestFilterOptions.GetCliOptions(),
        ..BaseImageOverrideOptions.GetCliOptions(),
        ..RegistryCredentialsOptions.GetCliOptions(),
        StorageServiceConnectionOption,
        PushOption,
        RetryOption,
        SkipPullingOption,
        SaveBuiltImagesOption,
        ParentImagesOption,
        ImageInfoOutputPathOption,
        ImageInfoSourcePathOption,
        SourceRepoOption,
        NoCacheOption,
        SourceRepoPrefixOption,
        BuildArgsOption,
        DockerBuildOption,
        SkipPlatformCheckOption,
        DigestsOutVarOption,
        InternalOption,
    ];

    public override IEnumerable<Argument> GetCliArguments() =>
    [
        ..base.GetCliArguments(),
        ..ManifestFilterOptions.GetCliArguments(),
        ..BaseImageOverrideOptions.GetCliArguments(),
        ..RegistryCredentialsOptions.GetCliArguments(),
    ];

    public override void Bind(ParseResult result)
    {
        base.Bind(result);
        FilterOptions.Bind(result);
        BaseImageOverrideOptions.Bind(result);
        CredentialsOptions.Bind(result);
        StorageServiceConnection = result.GetValue(StorageServiceConnectionOption);
        IsPushEnabled = result.GetValue(PushOption);
        IsRetryEnabled = result.GetValue(RetryOption);
        IsSkipPullingEnabled = result.GetValue(SkipPullingOption);
        SaveBuiltImagesPath = result.GetValue(SaveBuiltImagesOption);
        ParentImagesPath = result.GetValue(ParentImagesOption);
        ImageInfoOutputPath = result.GetValue(ImageInfoOutputPathOption);
        ImageInfoSourcePath = result.GetValue(ImageInfoSourcePathOption);
        SourceRepoUrl = result.GetValue(SourceRepoOption);
        NoCache = result.GetValue(NoCacheOption);
        SourceRepoPrefix = result.GetValue(SourceRepoPrefixOption);
        BuildArgs = result.GetValue(BuildArgsOption) ?? [];
        DockerBuildOptions = result.GetValue(DockerBuildOption) ?? [];
        SkipPlatformCheck = result.GetValue(SkipPlatformCheckOption);
        OutputVariableName = result.GetValue(DigestsOutVarOption);
        Internal = result.GetValue(InternalOption);
    }
}

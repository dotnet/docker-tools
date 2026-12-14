// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;

namespace Microsoft.DotNet.ImageBuilder.Commands;

public class GenerateBuildMatrixOptions : ManifestOptions, IFilterableOptions
{
    public ManifestFilterOptions FilterOptions { get; set; } = new ManifestFilterOptions();
    public MatrixType MatrixType { get; set; }
    public IEnumerable<string> CustomBuildLegGroups { get; set; } = [];
    public int ProductVersionComponents { get; set; }
    public string? ImageInfoPath { get; set; }
    public IEnumerable<string> DistinctMatrixOsVersions { get; set; } = [];
    public BaseImageOverrideOptions BaseImageOverrideOptions { get; set; } = new();
    public string? SourceRepoPrefix { get; set; }
    public string? SourceRepoUrl { get; set; }
    public RegistryCredentialsOptions CredentialsOptions { get; set; } = new();
    public bool TrimCachedImages { get; set; }
    public bool SplitDependencyGraph { get; set; }

    private const MatrixType DefaultMatrixType = MatrixType.PlatformDependencyGraph;

    private static readonly Option<MatrixType> MatrixTypeOption = new("--type")
    {
        Description = $"Type of matrix to generate. {EnumHelper.GetHelpTextOptions(DefaultMatrixType)}",
        DefaultValueFactory = _ => DefaultMatrixType
    };

    private static readonly Option<string[]> CustomBuildLegGroupsOption = new("--custom-build-leg-group")
    {
        Description = "Name of custom build leg group to use.",
        DefaultValueFactory = _ => [],
        AllowMultipleArgumentsPerToken = false
    };

    private static readonly Option<int> ProductVersionComponentsOption = new("--product-version-components")
    {
        Description = "Number of components of the product version considered to be significant",
        DefaultValueFactory = _ => 2
    };

    private static readonly Option<string?> ImageInfoOption = new("--image-info")
    {
        Description = "Path to image info file"
    };

    private static readonly Option<string[]> DistinctMatrixOsVersionsOption = new("--distinct-matrix-os-version")
    {
        Description = "OS version to be contained in its own distinct matrix",
        DefaultValueFactory = _ => [],
        AllowMultipleArgumentsPerToken = false
    };

    private static readonly Option<string?> SourceRepoPrefixOption = new("--source-repo-prefix")
    {
        Description = "Prefix to add to the external base image names when pulling them"
    };

    private static readonly Option<string?> SourceRepoOption = new("--source-repo")
    {
        Description = "Repo URL of the Dockerfile sources"
    };

    private static readonly Option<bool> TrimCachedImagesOption = new("--trim-cached-images")
    {
        Description = "Whether to trim cached images from the set of paths"
    };

    private static readonly Option<bool> SplitDependencyGraphOption = new("--split-dependency-graph")
    {
        Description = "Build the trunk of a dependency graph (the images most of its leaf images are built from) in one leg " +
            "and each remaining branch in its own leg of a separate '<matrix>Dependent' matrix (platformDependencyGraph " +
            "only). The trunk leg saves the images it builds (build --save-built-images) for the dependent legs to load " +
            "(build --parent-images)."
    };

    public override IEnumerable<Option> GetCliOptions() =>
    [
        ..base.GetCliOptions(),
        ..ManifestFilterOptions.GetCliOptions(),
        ..BaseImageOverrideOptions.GetCliOptions(),
        ..RegistryCredentialsOptions.GetCliOptions(),
        MatrixTypeOption,
        CustomBuildLegGroupsOption,
        ProductVersionComponentsOption,
        ImageInfoOption,
        DistinctMatrixOsVersionsOption,
        SourceRepoPrefixOption,
        SourceRepoOption,
        TrimCachedImagesOption,
        SplitDependencyGraphOption,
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
        MatrixType = result.GetValue(MatrixTypeOption);
        CustomBuildLegGroups = result.GetValue(CustomBuildLegGroupsOption) ?? [];
        ProductVersionComponents = result.GetValue(ProductVersionComponentsOption);
        ImageInfoPath = result.GetValue(ImageInfoOption);
        DistinctMatrixOsVersions = result.GetValue(DistinctMatrixOsVersionsOption) ?? [];
        SourceRepoPrefix = result.GetValue(SourceRepoPrefixOption);
        SourceRepoUrl = result.GetValue(SourceRepoOption);
        TrimCachedImages = result.GetValue(TrimCachedImagesOption);
        SplitDependencyGraph = result.GetValue(SplitDependencyGraphOption);
    }
}

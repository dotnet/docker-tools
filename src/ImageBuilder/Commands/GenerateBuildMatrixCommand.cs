// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.DotNet.ImageBuilder.Models.Image;
using Microsoft.DotNet.ImageBuilder.Models.Manifest;
using Microsoft.DotNet.ImageBuilder.ViewModel;

namespace Microsoft.DotNet.ImageBuilder.Commands;

public class GenerateBuildMatrixCommand : ManifestCommand<GenerateBuildMatrixOptions>
{
    private const string VersionRegGroupName = "Version";

    private readonly Lazy<ImageArtifactDetails?> _imageArtifactDetails;
    private static readonly char[] PathSeparators = ['/', '\\'];
    private static readonly Regex VersionRegex = new(@$"^(?<{VersionRegGroupName}>(\d|\.)+).*$");
    private readonly IImageCacheService _imageCacheService;
    private readonly ILogger<GenerateBuildMatrixCommand> _logger;
    private readonly ImageDigestCache _imageDigestCache;
    private readonly Lazy<ImageNameResolverForMatrix> _imageNameResolver;

    public GenerateBuildMatrixCommand(IManifestJsonService manifestJsonService, IImageCacheService imageCacheService, IManifestServiceFactory manifestServiceFactory, ILogger<GenerateBuildMatrixCommand> logger) : base(manifestJsonService)
    {
        _imageCacheService = imageCacheService ?? throw new ArgumentNullException(nameof(imageCacheService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _imageArtifactDetails = new Lazy<ImageArtifactDetails?>(() =>
        {
            if (Options.ImageInfoPath != null)
            {
                return ImageInfoHelper.LoadFromFile(Options.ImageInfoPath, Manifest, skipManifestValidation: true);
            }

            return null;
        });
        _imageDigestCache = new ImageDigestCache(
            new Lazy<IManifestService>(
                () => manifestServiceFactory.Create(Options.CredentialsOptions)));
        _imageNameResolver = new Lazy<ImageNameResolverForMatrix>(() =>
            new ImageNameResolverForMatrix(Options.BaseImageOverrideOptions, Manifest, Options.RepoPrefix, Options.SourceRepoPrefix));
    }

    protected override string Description => "Generate the Azure DevOps build matrix for building the images";

    public override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("GENERATING BUILD MATRIX");

        IEnumerable<BuildMatrixInfo> matrices = await GenerateMatrixInfoAsync(cancellationToken);
        LogDiagnostics(matrices);
        EmitVstsVariables(matrices);
    }

    private static List<List<PlatformInfo>> ConsolidateSubgraphs(
        IEnumerable<IEnumerable<PlatformInfo>> subgraphs, Func<PlatformInfo, string> getKey)
    {
        List<List<PlatformInfo>> subGraphsList = subgraphs.Select(subgraph => subgraph.ToList()).ToList();
        Dictionary<string, List<PlatformInfo>> subgraphsByRootDockerfilePath = [];
        HashSet<List<PlatformInfo>> subgraphsToDelete = [];

        foreach (List<PlatformInfo> subgraph in subGraphsList)
        {
            foreach (PlatformInfo platform in subgraph)
            {
                string key = getKey(platform);

                if (subgraphsByRootDockerfilePath.TryGetValue(key, out List<PlatformInfo>? commonSubgraph))
                {
                    // In some cases it is possible to have distinct PlatformInfo instances with the same Dockerfile path.
                    // This happens in the scenario where a Dockerfile path is duplicated/redefined in a separate image such
                    // as the case for Debian images that are contained both in the 6.0 multi-arch tag as well as
                    // the 6.0-bullseye-slim multi-arch tag. To account for that scenario we need to look up by Dockerfile path
                    // but also ensure that we're not getting the same subgraph that we're currently processing. That prevents us
                    // from getting the duplicated platform that exists within the same subgraph.
                    if (commonSubgraph != subgraph)
                    {
                        commonSubgraph.AddRange(subgraph);
                        subgraphsToDelete.Add(subgraph);
                    }
                }
                else
                {
                    subgraphsByRootDockerfilePath.Add(key, subgraph);
                }
            }
        }

        foreach (List<PlatformInfo> subGraphToDelete in subgraphsToDelete)
        {
            subGraphsList.Remove(subGraphToDelete);
        }

        return subGraphsList;
    }

    private void AddDockerfilePathLegs(
        BuildMatrixInfo matrix,
        BuildMatrixInfo dependentMatrix,
        IEnumerable<string> matrixNameParts,
        IGrouping<PlatformId, PlatformInfo> platformGrouping)
    {
        // Pass 1: Find direct dependencies from the Dockerfile's FROM statement
        IEnumerable<IEnumerable<PlatformInfo>> subgraphs = platformGrouping.GetCompleteSubgraphs(
            platform => Manifest.GetParents(platform, platformGrouping));

        // Pass 2: Combine subgraphs that have a common Dockerfile path for the root image
        subgraphs = ConsolidateSubgraphs(subgraphs, platform => platform.DockerfilePath);

        // Pass 3: Find dependencies amongst the subgraphs that result from custom leg groups
        // to produce a new set of subgraphs.
        subgraphs = subgraphs.GetCompleteSubgraphs(subgraph => GetCustomLegGroupingDependencies(subgraph, subgraphs))
            .Select(set => set.SelectMany(subgraph => subgraph))
            .ToArray();

        Dictionary<string, BuildLegInfo> buildLegsByDockerfilePath = [];
        foreach (IEnumerable<PlatformInfo> subgraph in subgraphs)
        {
            if (Options.SplitDependencyGraph &&
                TrySplitSubgraph(subgraph, platformGrouping, out List<PlatformInfo> parents, out List<List<PlatformInfo>> leaves))
            {
                BuildLegInfo parentLeg = AddDockerfilePathLeg(matrix, parents, matrixNameParts, platformGrouping, buildLegsByDockerfilePath);
                parentLeg.Variables.Add(("saveBuiltImages", "true"));
                string parentLegName = parentLeg.Variables.First(variable => variable.Name == "legName").Value;

                foreach (List<PlatformInfo> leaf in leaves)
                {
                    BuildLegInfo leafLeg = AddDockerfilePathLeg(dependentMatrix, leaf, matrixNameParts, platformGrouping, buildLegsByDockerfilePath);
                    leafLeg.Variables.Add(("parentImagesLeg", parentLegName));
                }
            }
            else
            {
                AddDockerfilePathLeg(matrix, subgraph, matrixNameParts, platformGrouping, buildLegsByDockerfilePath);
            }
        }
    }

    private static BuildLegInfo AddDockerfilePathLeg(
        BuildMatrixInfo matrix,
        IEnumerable<PlatformInfo> platforms,
        IEnumerable<string> matrixNameParts,
        IGrouping<PlatformId, PlatformInfo> platformGrouping,
        Dictionary<string, BuildLegInfo> buildLegsByDockerfilePath)
    {
        string[] dockerfilePaths = GetDockerfilePaths(platforms).ToArray();
        BuildLegInfo leg = new()
        {
            Name = GetDockerfilePathLegName(dockerfilePaths, matrixNameParts)
        };

        // Validate that we don't end up with multiple legs building the same Dockerfile. This would lead to a conflict in
        // image publishing.
        foreach (string dockerfilePath in dockerfilePaths)
        {
            if (buildLegsByDockerfilePath.TryGetValue(dockerfilePath, out BuildLegInfo? legWithDuplicateDockerfile))
            {
                throw new InvalidOperationException($"Dockerfile '{dockerfilePath}' in leg '{leg.Name}' is already included in leg '{legWithDuplicateDockerfile.Name}'. A Dockerfile can only be built in a single leg.");
            }

            buildLegsByDockerfilePath.Add(dockerfilePath, leg);
        }

        matrix.Legs.Add(leg);

        AddImageBuilderPathsVariable(dockerfilePaths, leg);
        AddCommonVariables(platformGrouping, platforms, leg);
        return leg;
    }

    /// <summary>
    /// Splits a dependency graph into its trunk, the Dockerfiles that more than half of the graph's leaf Dockerfiles are
    /// built from, and the remaining Dockerfiles grouped into branches that are connected without going through the trunk.
    /// The trunk is built in one leg and each branch in its own dependent leg. Returns false when splitting wouldn't add
    /// parallelism (no trunk or fewer than two branches) or when the graph involves custom leg groups, whose dependencies
    /// span whole subgraphs.
    /// </summary>
    private bool TrySplitSubgraph(
        IEnumerable<PlatformInfo> subgraph,
        IGrouping<PlatformId, PlatformInfo> platformGrouping,
        out List<PlatformInfo> parents,
        out List<List<PlatformInfo>> leaves)
    {
        List<PlatformInfo> platforms = subgraph.ToList();
        parents = [];
        leaves = [];

        if (platforms.Any(platform => Options.CustomBuildLegGroups.Any(platform.CustomLegGroups.ContainsKey)))
        {
            return false;
        }

        // A Dockerfile can be defined by more than one platform, so the graph is built over Dockerfiles.
        Dictionary<string, HashSet<string>> parentDockerfiles = platforms
            .GroupBy(platform => platform.Model.Dockerfile)
            .ToDictionary(
                group => group.Key,
                group => group
                    .SelectMany(platform => Manifest.GetParents(platform, platformGrouping))
                    .Where(platforms.Contains)
                    .Select(parent => parent.Model.Dockerfile)
                    .Where(parent => parent != group.Key)
                    .ToHashSet());

        Dictionary<string, List<string>> childDockerfiles = parentDockerfiles.Keys.ToDictionary(dockerfile => dockerfile, _ => new List<string>());
        foreach ((string dockerfile, HashSet<string> dockerfileParents) in parentDockerfiles)
        {
            foreach (string parent in dockerfileParents)
            {
                childDockerfiles[parent].Add(dockerfile);
            }
        }

        HashSet<string> leafDockerfiles = childDockerfiles.Where(entry => entry.Value.Count == 0).Select(entry => entry.Key).ToHashSet();
        Dictionary<string, HashSet<string>> descendantLeaves = [];
        HashSet<string> GetDescendantLeaves(string dockerfile)
        {
            if (!descendantLeaves.TryGetValue(dockerfile, out HashSet<string>? result))
            {
                result = leafDockerfiles.Contains(dockerfile)
                    ? [dockerfile]
                    : childDockerfiles[dockerfile].SelectMany(GetDescendantLeaves).ToHashSet();
                descendantLeaves[dockerfile] = result;
            }

            return result;
        }

        HashSet<string> trunk = parentDockerfiles.Keys
            .Where(dockerfile => !leafDockerfiles.Contains(dockerfile) && GetDescendantLeaves(dockerfile).Count * 2 > leafDockerfiles.Count)
            .ToHashSet();

        if (trunk.Count == 0)
        {
            return false;
        }

        // Dockerfiles connected by a FROM that doesn't involve the trunk are built in the same branch.
        Dictionary<string, string> branchRoots = parentDockerfiles.Keys.Where(dockerfile => !trunk.Contains(dockerfile)).ToDictionary(dockerfile => dockerfile);
        string FindRoot(string dockerfile) =>
            branchRoots[dockerfile] == dockerfile ? dockerfile : branchRoots[dockerfile] = FindRoot(branchRoots[dockerfile]);
        foreach ((string dockerfile, HashSet<string> dockerfileParents) in parentDockerfiles.Where(entry => !trunk.Contains(entry.Key)))
        {
            foreach (string parent in dockerfileParents.Where(parent => !trunk.Contains(parent)))
            {
                branchRoots[FindRoot(dockerfile)] = FindRoot(parent);
            }
        }

        parents = platforms.Where(platform => trunk.Contains(platform.Model.Dockerfile)).ToList();
        leaves = platforms
            .Where(platform => !trunk.Contains(platform.Model.Dockerfile))
            .GroupBy(platform => FindRoot(platform.Model.Dockerfile))
            .Select(group => group.ToList())
            .ToList();

        return leaves.Count >= 2;
    }

    private IEnumerable<IEnumerable<PlatformInfo>> GetCustomLegGroupingDependencies(
        IEnumerable<PlatformInfo> subgraph, IEnumerable<IEnumerable<PlatformInfo>> subgraphs)
    {
        IEnumerable<IEnumerable<PlatformInfo>> dependencySubgraphs = subgraph
            .Select(platform =>
            {
                // Find the subgraphs of the platforms that are the custom leg dependencies of this platform
                IEnumerable<IEnumerable<PlatformInfo>> dependencySubgraphs =
                    GetCustomLegGroupPlatforms(platform)
                        .Select(dependency =>
                            subgraphs
                                .Where(otherSubgraph => subgraph != otherSubgraph)
                                .FirstOrDefault(otherSubgraph => otherSubgraph.Contains(dependency)))
                        .Where(subgraph => subgraph is not null)
                        .Cast<IEnumerable<PlatformInfo>>()
                        .Distinct();

                if (dependencySubgraphs.Count() > 1)
                {
                    throw new NotSupportedException(
                        $"Platform '{platform.DockerfilePathRelativeToManifest}' has a custom leg group dependency on more than one subgraphs.");
                }

                return dependencySubgraphs.FirstOrDefault();
            })
            .Distinct()
            .Where(subgraph => subgraph != null)
            .Cast<IEnumerable<PlatformInfo>>()
            .ToArray();

        return dependencySubgraphs;
    }

    private static string[] GetDockerfilePaths(IEnumerable<PlatformInfo> platforms)
    {
        return platforms
            .Select(platform => platform.Model.Dockerfile)
            .Distinct()
            .ToArray();
    }

    private IEnumerable<PlatformInfo> GetCustomLegGroupPlatforms(PlatformInfo platform, CustomBuildLegDependencyType? dependencyType = null)
    {
        return Options.CustomBuildLegGroups
            .Select(groupName =>
            {
                platform.CustomLegGroups.TryGetValue(groupName, out CustomBuildLegGroup? group);
                return group;
            })
            .Where(group => group != null && (!dependencyType.HasValue || group?.Type == dependencyType))
            .Cast<CustomBuildLegGroup>()
            .SelectMany(group =>
            {
                IEnumerable<PlatformInfo> dependencyPlatforms = group.Dependencies
                    .Select(dependency => Manifest.GetPlatformByTag(dependency));
                return dependencyPlatforms
                    .Concat(dependencyPlatforms
                        .SelectMany(dependencyPlatform => Manifest.GetAncestors(dependencyPlatform, Manifest.GetFilteredPlatforms())));
            })
            .Distinct();
    }

    private static void AddImageBuilderPathsVariable(string[] dockerfilePaths, BuildLegInfo leg)
    {
        string pathArgs = dockerfilePaths
            .Distinct()
            .Select(path => $"--{DockerfileFilterOptions.PathOptionName} {path}")
            .Aggregate((working, next) => $"{working} {next}");
        leg.Variables.Add(("imageBuilderPaths", pathArgs));
    }

    private static void AddCommonVariables(
        IGrouping<PlatformId, PlatformInfo> platformGrouping, IEnumerable<PlatformInfo> subgraph, BuildLegInfo leg)
    {
        string fullyQualifiedLegName =
            (platformGrouping.Key.OsVersion ?? platformGrouping.Key.OS.GetDockerName()) +
            platformGrouping.Key.Architecture.GetDisplayName() +
            leg.Name;

        leg.Variables.Add(("legName", fullyQualifiedLegName));
        leg.Variables.Add(("osType", platformGrouping.Key.OS.GetDockerName()));
        leg.Variables.Add(("architecture", platformGrouping.Key.Architecture.GetDockerName()));

        string[] osVersions = subgraph
            .Select(platform => $"--{PlatformFilterOptions.OsVersionOptionName} {platform.Model.OsVersion}")
            .Distinct()
            .ToArray();
        leg.Variables.Add(("osVersions", string.Join(" ", osVersions)));
    }

    private string? GetProductVersion(ImageInfo image)
    {
        if (image.ProductVersion is null)
        {
            return null;
        }

        Match match = VersionRegex.Match(image.ProductVersion);
        if (match.Success)
        {
            if (Options.ProductVersionComponents <= 0)
            {
                throw new InvalidOperationException($"The {nameof(Options.ProductVersionComponents)} option must be set to a value greater than zero.");
            }

            Version version = Version.Parse(match.Groups[VersionRegGroupName].Value);

            // We can't call ToString with a number that's greater than the number of components in the actual
            // version.  So we first need to determine how many components are in the version and then get the
            // number of components specified in the options or contained by the actual version value, whichever is smaller.
            int componentCount = Math.Min(version.ToString().Count(c => c == '.') + 1, Options.ProductVersionComponents);
            return version.ToString(componentCount);
        }

        return null;
    }

    private static string? GetNormalizedOsVersion(string? osVersion) =>
        osVersion?
            .Replace("nanoserver", "windows")
            .Replace("windowsservercore", "windows")
            .Replace("ltsc2019", "1809");

    private void AddVersionedOsLegs(BuildMatrixInfo matrix,
        IGrouping<PlatformId, PlatformInfo> platformGrouping)
    {
        IEnumerable<PlatformInfo> allPlatforms = Manifest.GetAllPlatforms();

        // Pass 1: Get the set of subgraphs of all platforms grouped by their FROM dependencies as well as any
        // integral custom leg dependencies. We use all platforms as the set of platforms to walk the graph because
        // there can be edge cases where Dockerfiles share a parent Dockerfile that was not built (pulled from
        // cache). The parent Dockerfile doesn't need to be tested but it still needs to be included in the graph
        // generation, otherwise the two sibling Dockerfiles would end up in separate build legs. We filter the set
        // of platforms in Pass 2 to only test what was already built.
        IEnumerable<IEnumerable<PlatformInfo>> subgraphs = platformGrouping
            .GetCompleteSubgraphs(platform =>
                Manifest.GetParents(platform, allPlatforms)
                    .Union(GetCustomLegGroupPlatforms(platform, CustomBuildLegDependencyType.Integral)));

        // Pass 2: Filter subgraphs to only images that are in the current platform group
        subgraphs = subgraphs
            .Select(subgraph => subgraph
                .Where(platform => platformGrouping.Contains(platform)));

        // Pass 3: Combine subgraphs that have matching roots. This combines any duplicated platforms into a single subgraph.
        subgraphs = ConsolidateSubgraphs(subgraphs,
            platform => platform.GetUniqueKey(Manifest.GetImageByPlatform(platform)));

        // Pass 4: Append any supplemental custom leg dependencies to each subgraph
        subgraphs = subgraphs
            .Select(subgraph => subgraph.Union(subgraph.SelectMany(platform => GetCustomLegGroupPlatforms(platform, CustomBuildLegDependencyType.Supplemental))));

        // Pass 5: Append the parent graph of each platform to each respective subgraph
        subgraphs = subgraphs.GetCompleteSubgraphs(
            subgraph => subgraph.Select(platform => Manifest.GetAncestors(platform, platformGrouping)))
            .Select(set => set
                .SelectMany(subgraph => subgraph)
                .Distinct())
            .ToArray();

        List<List<PlatformInfo>> consolidatedSubGraphs = ConsolidateSubGraphs(subgraphs);

        foreach (IEnumerable<PlatformInfo> subgraph in consolidatedSubGraphs)
        {
            PlatformInfo platform = subgraph.First();
            ImageInfo image = Manifest.GetImageByPlatform(platform);
            string osVariant = platform.BaseOsVersion;
            string? productVersion = GetProductVersion(image);
            BuildLegInfo leg = new()
            {
                Name = $"{(productVersion is not null ? productVersion + "-" : string.Empty)}{osVariant}-{Manifest.GetRepoByImage(image).Id}"
                    .Replace("/", "-")
            };
            matrix.Legs.Add(leg);

            AddCommonVariables(platformGrouping, subgraph, leg);
            leg.Variables.Add(("productVersion", productVersion));
            leg.Variables.Add(("osVariant", osVariant));
            AddImageBuilderPathsVariable(GetDockerfilePaths(subgraph).ToArray(), leg);
        }
    }

    private List<List<PlatformInfo>> ConsolidateSubGraphs(IEnumerable<IEnumerable<PlatformInfo>> subgraphs)
    {
        // Combine platforms which share Dockerfile paths and product version.
        List<List<PlatformInfo>> consolidatedSubGraphs = [];
        foreach (IEnumerable<PlatformInfo> graph in subgraphs)
        {
            // Look through the list of consolidated graphs we've collected so far. Find the one, if any, that has a platform
            // which matches.
            List<PlatformInfo>? matchingPlatformGraph = consolidatedSubGraphs
                .FirstOrDefault(consolidatedGraph =>
                    consolidatedGraph.Any(consolidatedPlatform =>
                        graph.Any(platform =>
                            platform.DockerfilePathRelativeToManifest == consolidatedPlatform.DockerfilePathRelativeToManifest &&
                            GetProductVersion(Manifest.GetImageByPlatform(platform)) ==
                                GetProductVersion(Manifest.GetImageByPlatform(consolidatedPlatform)))));

            if (matchingPlatformGraph is not null)
            {
                matchingPlatformGraph.AddRange(graph);
            }
            else
            {
                consolidatedSubGraphs.Add(graph.ToList());
            }
        }

        return consolidatedSubGraphs;
    }

    private static void EmitVstsVariables(IEnumerable<BuildMatrixInfo> matrices)
    {
        // Emit the special syntax to set a VSTS build definition matrix variable
        // ##vso[task.setvariable variable=x;isoutput=true]{ \"a\": { \"v1\": \"1\" }, \"b\": { \"v1\": \"2\" } }
        foreach (BuildMatrixInfo matrix in matrices)
        {
            string legs = matrix.OrderedLegs
                .Select(leg =>
                {
                    string variables = leg.Variables
                        .Select(var => $" \"{var.Name}\": \"{var.Value}\"")
                        .Aggregate((working, next) => $"{working},{next}");
                    return $" \"{leg.Name}\": {{{variables} }}";
                })
                .Aggregate((working, next) => $"{working},{next}");
            Console.Out.WriteLine(PipelineHelper.FormatOutputVariable(matrix.Name, $"{{{legs}}}"));
        }

        // Workaround for https://github.com/dotnet/docker-tools/issues/2124. Prevents dropping variables if
        // logger output is not finished flushing when ImageBuilder exits.
        Console.Out.Flush();
    }

    /// <summary>
    /// Builds the leg name from the specified Dockerfile path. Any parts of the Dockerfile path that
    /// are in common with the containing matrix name are trimmed. The resulting leg name uses '-' characters as word
    /// separators.
    /// </summary>
    private static string GetDockerfilePathLegName(IEnumerable<string> dockerfilePath, IEnumerable<string> matrixNameParts)
    {
        string legName = dockerfilePath.First().Split(PathSeparators)
            .Where(subPart =>
                !matrixNameParts.Any(matrixPart => matrixPart.StartsWith(subPart, StringComparison.OrdinalIgnoreCase)))
            .Aggregate((working, next) => $"{working}-{next}");

        if (dockerfilePath.Count() > 1)
        {
            legName += "-graph";
        }

        return legName;
    }

    /// <summary>
    /// Formats a matrix name by joining the specified parts. The resulting matrix name is camelCased.
    /// Any '-' occurrences within the specified parts will be treated as word boundaries.
    /// </summary>
    private static string FormatMatrixName(IEnumerable<string> parts)
    {
        string[] allParts = parts.SelectMany(part => part.Split('-')).ToArray();
        return allParts.First() + string.Join(string.Empty, allParts.Skip(1).Select(part => part.FirstCharToUpper()));
    }

    private async Task<IEnumerable<PlatformInfo>> GetPlatformsAsync(CancellationToken cancellationToken)
    {
        IEnumerable<RepoInfo> filteredRepos = Manifest.FilteredRepos.ToList();

        if (_imageArtifactDetails.Value is null)
        {
            return filteredRepos.SelectMany(repo => repo.FilteredImages).SelectMany(image => image.FilteredPlatforms);
        }

        IEnumerable<(PlatformInfo PlatformInfo, ImageData? ImageData, PlatformData? PlatformData)> platformMappings =
            filteredRepos.SelectMany(repo =>
                repo.FilteredImages
                    .SelectMany(image => image.FilteredPlatforms)
                    .Select(platform =>
                    {
                        (PlatformData Platform, ImageData Image)? matchingPlatform = ImageInfoHelper.GetMatchingPlatformData(platform, repo, _imageArtifactDetails.Value);
                        return (platform, matchingPlatform?.Image, matchingPlatform?.Platform);
                    })
                    .Where(platformMapping => platformMapping.Platform is null || !platformMapping.Platform.IsUnchanged));

        if (!Options.TrimCachedImages)
        {
            return platformMappings.Select(platformMapping => platformMapping.PlatformInfo);
        }

        _logger.LogInformation("Trimming platforms based on image cache state...");

        // Here we will trim the platforms based on their image cache state. This reduces the amount of jobs that need to
        // be run. Otherwise, you may spin up a bunch of jobs that end up processing a bunch of cached images and
        // essentially becomes a no-op.

        // We need to group the platforms according to their parent dependency hierarchy. This is important because we must
        // treat the hierarchy as a unit. For example, if runtime-deps is cached but runtime (which is a descendant of
        // runtime-deps) is not, then we need to ensure that both runtime-deps and runtime is included. We do not want to
        // trim just the runtime-deps platform in that case.
        IEnumerable<IEnumerable<(PlatformInfo PlatformInfo, ImageData? ImageData, PlatformData? PlatformData)>> subgraphs =
            platformMappings.GetCompleteSubgraphs(
                platformGrouping =>
                    Manifest.GetParents(
                        platformGrouping.PlatformInfo,
                        platformMappings.Select(m => m.PlatformInfo)
                    ).Select(platformInfo => platformMappings.First(mapping => mapping.PlatformInfo == platformInfo)));

        ConcurrentBag<PlatformInfo> nonCachedPlatforms = [];
        await Parallel.ForEachAsync(subgraphs, cancellationToken, async (subgraph, outerCt) =>
        {
            ConcurrentBag<PlatformInfo> subgraphNonCachedPlatforms = [];
            await Parallel.ForEachAsync(subgraph, outerCt, async (platformMapping, ct) =>
            {
                if (platformMapping.PlatformData is null)
                {
                    _logger.LogInformation(
                        "Image info not found for '{DockerfilePath}'. Including path in matrix.",
                        platformMapping.PlatformInfo.DockerfilePath);
                    subgraphNonCachedPlatforms.Add(platformMapping.PlatformInfo);
                    return;
                }

                ImageCacheResult cacheResult = await _imageCacheService.CheckForCachedImageAsync(
                    platformMapping.ImageData,
                    platformMapping.PlatformData,
                    _imageDigestCache,
                    _imageNameResolver.Value,
                    Options.SourceRepoUrl,
                    isLocalBaseImageExpected: false,
                    Options.IsDryRun,
                    ct);

                bool includePlatformInMatrix = !cacheResult.State.HasFlag(ImageCacheState.Cached);

                _logger.LogInformation(
                    "Image '{DockerfilePath}' cache state is {CacheState}. Included in matrix: {IncludedInMatrix}",
                    platformMapping.PlatformInfo.DockerfilePath,
                    cacheResult.State,
                    includePlatformInMatrix);

                if (includePlatformInMatrix)
                {
                    subgraphNonCachedPlatforms.Add(platformMapping.PlatformInfo);
                }
            });

            // As mentioned above, we need to treat the hierarchy as a unit so even though a subset of the platforms
            // in the hierarchy may be cached, they all need to be included. Only in the case where they're all
            // cached, should they be excluded. To determine what needs to be included, it can be simplified to just
            // check whether there are any platforms identified within the hierarchy as not being cached. If so, then
            // include the whole hierarchy as non-cached platforms.
            if (!subgraphNonCachedPlatforms.IsEmpty)
            {
                foreach ((PlatformInfo PlatformInfo, ImageData? ImageData, PlatformData? PlatformData) platformMapping in subgraph)
                {
                    nonCachedPlatforms.Add(platformMapping.PlatformInfo);
                }
            }
        });

        return nonCachedPlatforms.OrderBy(platform => platform.DockerfilePath);
    }

    public async Task<IEnumerable<BuildMatrixInfo>> GenerateMatrixInfoAsync(CancellationToken cancellationToken)
    {
        List<BuildMatrixInfo> matrices = [];

        // The sort order used here is arbitrary and simply helps the readability of the output.
        IOrderedEnumerable<IGrouping<PlatformId, PlatformInfo>> platformGroups = (await GetPlatformsAsync(cancellationToken))
            .GroupBy(CreatePlatformId)
            .OrderBy(platformGroup => platformGroup.Key.OS)
            .ThenByDescending(platformGroup => platformGroup.Key.OsVersion)
            .ThenBy(platformGroup => platformGroup.Key.Architecture);

        foreach (IGrouping<PlatformId, PlatformInfo> platformGrouping in platformGroups)
        {
            string[] matrixNameParts =
            [
                GetOsMatrixNamePart(platformGrouping.Key),
                platformGrouping.Key.Architecture.GetDisplayName()
            ];
            BuildMatrixInfo matrix = new() { Name = FormatMatrixName(matrixNameParts) };
            matrices.Add(matrix);

            if (Options.MatrixType == MatrixType.PlatformDependencyGraph)
            {
                BuildMatrixInfo dependentMatrix = new() { Name = FormatMatrixName([.. matrixNameParts, "dependent"]) };
                AddDockerfilePathLegs(matrix, dependentMatrix, matrixNameParts, platformGrouping);
                if (dependentMatrix.Legs.Count > 0)
                {
                    matrices.Add(dependentMatrix);
                }
            }
            else if (Options.MatrixType == MatrixType.PlatformVersionedOs)
            {
                AddVersionedOsLegs(matrix, platformGrouping);
            }
        }

        // Guard against any duplicate leg names: https://github.com/dotnet/docker-tools/issues/891
        foreach (BuildMatrixInfo matrix in matrices)
        {
            List<string> duplicateLegNames = matrix.Legs
                .Select(leg => leg.Name)
                .GroupBy(name => name)
                .Where(grouping => grouping.Count() > 1)
                .Select(grouping => grouping.Key)
                .ToList();

            if (duplicateLegNames.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Duplicate leg name(s) found in matrix '{matrix.Name}': {string.Join(", ", duplicateLegNames)}");
            }
        }

        return matrices;
    }

    private PlatformId CreatePlatformId(PlatformInfo platform)
    {
        // The build OS version determines which build host/agent the platform is grouped onto,
        // which may differ from the base image's OS version (BaseOsVersion).
        string? osVersion = Options.DistinctMatrixOsVersions.Contains(platform.BuildOsVersion)
            ? platform.BuildOsVersion
            : platform.Model.OS != OS.Linux ? GetNormalizedOsVersion(platform.BuildOsVersion) : null;

        return new PlatformId
        {
            OS = platform.Model.OS,
            OsVersion = osVersion,
            Architecture = platform.Model.Architecture
        };
    }

    private static string GetOsMatrixNamePart(PlatformId platformId)
    {
        if (platformId.OsVersion != null)
        {
            return platformId.OsVersion;
        }

        return platformId.OS.GetDockerName();
    }

    private void LogDiagnostics(IEnumerable<BuildMatrixInfo> matrices)
    {
        // Write out the matrices in a human friendly format
        foreach (BuildMatrixInfo matrix in matrices)
        {
            _logger.LogInformation("  {MatrixName}:", matrix.Name);
            foreach (BuildLegInfo leg in matrix.OrderedLegs)
            {
                _logger.LogInformation("    {LegName}:", leg.Name);
                foreach ((string name, string value) in leg.Variables)
                {
                    _logger.LogInformation("      {VariableName}: {VariableValue}", name, value);
                }
            }
        }
    }

    private sealed class PlatformId : IEquatable<PlatformId>
    {
        public Architecture Architecture { get; set; }
        public OS OS { get; set; }
        public string? OsVersion { get; set; }

        public bool Equals(PlatformId? other)
        {
            if (other is null)
            {
                return false;
            }

            return Architecture == other.Architecture
                && OS == other.OS
                && OsVersion == other.OsVersion;
        }

        public override bool Equals(object? obj) => Equals(obj as PlatformId);

        public override int GetHashCode() => $"{Architecture}-{OS}-{OsVersion}".GetHashCode();
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

public static class DependencyGraphExtensions
{
    extension(Manifest manifest)
    {
        public DependencyGraph CreateDependencyGraph()
        {
            Dictionary<PlatformKey, PlatformEntry> platforms = [];
            Dictionary<PlatformKey, IReadOnlyList<PlatformKey>> dependencies = [];
            Dictionary<PlatformKey, List<PlatformKey>> dependents = [];
            List<string> errors = [];

            foreach (PlatformEntry platformEntry in manifest.GetAllPlatformEntries())
            {
                platforms.Add(platformEntry.Key, platformEntry);
                dependents.Add(platformEntry.Key, []);
            }

            foreach (PlatformEntry platformEntry in platforms.Values)
            {
                PlatformKey platformKey = platformEntry.Key;
                List<PlatformKey> platformDependencies = [];
                dependencies.Add(platformKey, platformDependencies);

                foreach (PlatformKey dependencyKey in platformEntry.ImagePlatform.DependsOn)
                {
                    if (!dependents.TryGetValue(dependencyKey, out List<PlatformKey>? dependentsOfDependency))
                    {
                        errors.Add($"Platform '{platformKey}' depends on '{dependencyKey}', which is"
                            + " not a platform in the manifest.");
                    }
                    else if (!platformDependencies.Contains(dependencyKey))
                    {
                        platformDependencies.Add(dependencyKey);
                        dependentsOfDependency.Add(platformKey);
                    }
                }
            }

            List<List<PlatformKey>> cycles = FindCycles(dependencies);
            foreach (List<PlatformKey> cycle in cycles)
            {
                string path = string.Join(" -> ", cycle);
                errors.Add($"Platform '{cycle[0]}' depends on itself: {path}.");
            }

            if (errors.Count > 0)
            {
                throw new ImageBuilderConfigurationException($"""
                    The manifest has {errors.Count} dependency error(s):
                    {string.Join(Environment.NewLine, errors)}
                    """);
            }

            Dictionary<PlatformKey, IReadOnlyList<PlatformKey>> readOnlyDependents = dependents.ToDictionary(
                pair => pair.Key,
                IReadOnlyList<PlatformKey> (pair) => pair.Value);

            return new DependencyGraph(
                Platforms: platforms,
                Dependencies: dependencies,
                Dependents: readOnlyDependents);
        }
    }

    extension(DependencyGraph graph)
    {
        public IEnumerable<PlatformKey> GetRoots() =>
            graph.Dependencies
                .Where(pair => pair.Value.Count == 0)
                .Select(pair => pair.Key);

        /// <summary>
        /// Returns the selected platform keys in dependency order.
        /// </summary>
        /// <exception cref="ImageBuilderConfigurationException">A selected key is not in the graph.</exception>
        public List<PlatformKey> GetBuildOrder(IEnumerable<PlatformKey> platformKeys, bool includeDependencies)
        {
            HashSet<PlatformKey> selected = [.. platformKeys];
            PlatformKey[] unknownKeys = selected.Where(key => !graph.Platforms.ContainsKey(key)).ToArray();

            if (unknownKeys.Length > 0)
            {
                throw new ImageBuilderConfigurationException($"""
                    Unknown platform key(s):
                    {string.Join(Environment.NewLine, unknownKeys.Select(key => $"Platform '{key}' is not in the manifest."))}
                    """);
            }

            List<PlatformKey> buildOrder = [];
            HashSet<PlatformKey> visited = [];

            foreach (PlatformKey key in graph.Platforms.Keys)
            {
                if (selected.Contains(key))
                {
                    Visit(key);
                }
            }

            return buildOrder;

            void Visit(PlatformKey key)
            {
                if (!visited.Add(key))
                {
                    return;
                }

                foreach (PlatformKey dependency in graph.Dependencies[key])
                {
                    Visit(dependency);
                }

                if (includeDependencies || selected.Contains(key))
                {
                    buildOrder.Add(key);
                }
            }
        }
    }

    private static List<List<PlatformKey>> FindCycles(Dictionary<PlatformKey, IReadOnlyList<PlatformKey>> dependencies)
    {
        List<List<PlatformKey>> cycles = [];
        HashSet<PlatformKey> finished = [];
        List<PlatformKey> path = [];

        foreach (PlatformKey platformKey in dependencies.Keys)
        {
            DepthFirstSearch(platformKey);
        }

        return cycles;

        void DepthFirstSearch(PlatformKey platformKey)
        {
            if (finished.Contains(platformKey))
            {
                return;
            }

            int cycleStart = path.IndexOf(platformKey);
            if (cycleStart >= 0)
            {
                List<PlatformKey> cycle = path[cycleStart..];
                cycle.Add(platformKey);
                cycles.Add(cycle);
                return;
            }

            path.Add(platformKey);
            foreach (PlatformKey dependencyKey in dependencies[platformKey])
            {
                DepthFirstSearch(dependencyKey);
            }

            path.RemoveAt(path.Count - 1);
            finished.Add(platformKey);
        }
    }
}

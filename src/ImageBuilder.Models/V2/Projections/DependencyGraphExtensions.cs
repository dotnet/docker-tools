// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

public static class DependencyGraphExtensions
{
    extension(Manifest manifest)
    {
        public DependencyGraph CreateDependencyGraph()
        {
            PlatformEntry[] platformEntries = [.. manifest.GetAllPlatformEntries()];
            Dictionary<PlatformKey, List<PlatformKey>> dependencies = [];
            Dictionary<PlatformKey, List<PlatformKey>> dependents = [];
            List<string> errors = [];

            foreach (PlatformEntry platformEntry in platformEntries)
            {
                dependencies.Add(platformEntry.Key, []);
                dependents.Add(platformEntry.Key, []);
            }

            foreach (PlatformEntry platformEntry in platformEntries)
            {
                PlatformKey platformKey = platformEntry.Key;
                List<PlatformKey> platformDependencies = dependencies[platformKey];

                foreach ((string reference, PlatformKey dependencyKey) in platformEntry.ImagePlatform.DependsOn)
                {
                    if (!dependents.TryGetValue(dependencyKey, out List<PlatformKey>? dependentsOfDependency))
                    {
                        errors.Add($"Platform '{platformKey}' depends on '{dependencyKey}' for '{reference}', which is"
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
                string errorList = string.Join(Environment.NewLine, errors);
                throw new InvalidDataException(
                    $"The manifest has {errors.Count} dependency error(s):{Environment.NewLine}{errorList}");
            }

            return new DependencyGraph(dependencies, dependents);
        }
    }

    extension(DependencyGraph graph)
    {
        public IEnumerable<PlatformKey> GetRoots() =>
            graph.Dependencies
                .Where(pair => pair.Value.Count == 0)
                .Select(pair => pair.Key);

        public IReadOnlyList<IReadOnlyList<PlatformKey>> GetBuildWaves() =>
            ComputeBuildWaves(graph, included: null, allDependenciesIncluded: true);

        public IReadOnlyList<IReadOnlyList<PlatformKey>> GetBuildWaves(
            IEnumerable<PlatformKey> platformKeys,
            bool includeDependencies)
        {
            HashSet<PlatformKey> included = platformKeys.TryGetNonEnumeratedCount(out int count)
                ? new(count)
                : [];
            HashSet<PlatformKey>? missingKeys = null;

            foreach (PlatformKey key in platformKeys)
            {
                if (graph.Dependencies.ContainsKey(key))
                {
                    included.Add(key);
                }
                else
                {
                    missingKeys ??= [];
                    missingKeys.Add(key);
                }
            }

            if (missingKeys is not null)
            {
                string errorList = string.Join(
                    Environment.NewLine,
                    missingKeys.Select(key => $"Platform '{key}' is not in the manifest."));
                throw new ArgumentException(
                    $"Invalid platform key(s):{Environment.NewLine}{errorList}",
                    nameof(platformKeys));
            }

            if (includeDependencies && included.Count > 0)
            {
                Stack<PlatformKey> pending = new(included);
                while (pending.Count > 0)
                {
                    PlatformKey current = pending.Pop();
                    foreach (PlatformKey dependency in graph.Dependencies[current])
                    {
                        if (included.Add(dependency))
                        {
                            pending.Push(dependency);
                        }
                    }
                }
            }

            if (included.Count == graph.Dependencies.Count)
            {
                return ComputeBuildWaves(graph, included: null, allDependenciesIncluded: true);
            }

            return ComputeBuildWaves(graph, included, allDependenciesIncluded: includeDependencies);
        }
    }

    private static List<IReadOnlyList<PlatformKey>> ComputeBuildWaves(
        DependencyGraph graph,
        HashSet<PlatformKey>? included,
        bool allDependenciesIncluded)
    {
        int nodeCount = included?.Count ?? graph.Dependencies.Count;
        if (nodeCount == 0)
        {
            return [];
        }

        Dictionary<PlatformKey, int> manifestOrder = new(nodeCount);
        int[] remainingDependencies = new int[nodeCount];
        List<PlatformKey> currentWave = [];

        int index = 0;
        foreach ((PlatformKey key, List<PlatformKey> deps) in graph.Dependencies)
        {
            if (included is not null && !included.Contains(key))
            {
                continue;
            }

            int dependencyCount = allDependenciesIncluded
                ? deps.Count
                : CountIncluded(deps, included!);

            manifestOrder.Add(key, index);
            remainingDependencies[index] = dependencyCount;
            if (dependencyCount == 0)
            {
                currentWave.Add(key);
            }

            index++;
        }

        List<IReadOnlyList<PlatformKey>> waves = [];
        int processedCount = 0;

        while (currentWave.Count > 0)
        {
            waves.Add(currentWave);
            processedCount += currentWave.Count;

            List<PlatformKey>? nextWave = null;
            foreach (PlatformKey builtKey in currentWave)
            {
                foreach (PlatformKey dependent in graph.Dependents[builtKey])
                {
                    if (manifestOrder.TryGetValue(dependent, out int dependentIndex)
                        && --remainingDependencies[dependentIndex] == 0)
                    {
                        nextWave ??= [];
                        nextWave.Add(dependent);
                    }
                }
            }

            if (nextWave is null)
            {
                break;
            }

            if (nextWave.Count > 1)
            {
                nextWave.Sort((a, b) => manifestOrder[a].CompareTo(manifestOrder[b]));
            }

            currentWave = nextWave;
        }

        if (processedCount != nodeCount)
        {
            throw new InvalidOperationException("Cannot compute build waves because the dependency graph contains a cycle.");
        }

        return waves;
    }

    private static int CountIncluded(List<PlatformKey> keys, HashSet<PlatformKey> included)
    {
        int count = 0;
        foreach (PlatformKey key in keys)
        {
            if (included.Contains(key))
            {
                count++;
            }
        }

        return count;
    }

    private static List<List<PlatformKey>> FindCycles(Dictionary<PlatformKey, List<PlatformKey>> dependencies)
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

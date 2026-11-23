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

                foreach ((string reference, string value) in platformEntry.ImagePlatform.DependsOn)
                {
                    if (!PlatformKey.TryParse(value, out PlatformKey dependencyKey))
                    {
                        errors.Add($"Platform '{platformKey}' depends on '{value}' for '{reference}', which is not a valid platform key.");
                    }
                    else if (!dependents.TryGetValue(dependencyKey, out List<PlatformKey>? dependentsOfDependency))
                    {
                        errors.Add($"Platform '{platformKey}' depends on '{value}' for '{reference}', which is not a platform in the manifest.");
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
                throw new InvalidDataException($"The manifest has {errors.Count} dependency error(s):{Environment.NewLine}{errorList}");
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

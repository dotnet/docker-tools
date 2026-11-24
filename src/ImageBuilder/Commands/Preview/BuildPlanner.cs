// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public static class BuildPlanner
{
    public static BuildPlan CreatePlan(
        ManifestFile manifestFile,
        IReadOnlyList<PlatformKey> selectedKeys,
        bool includeDependencies)
    {
        DependencyGraph graph = manifestFile.Manifest.CreateDependencyGraph();
        List<string> errors = [];
        List<PlatformKey> validSelectedKeys = [];
        HashSet<PlatformKey> missingKeys = [];

        foreach (PlatformKey key in selectedKeys)
        {
            if (graph.Platforms.ContainsKey(key))
            {
                validSelectedKeys.Add(key);
            }
            else if (missingKeys.Add(key))
            {
                errors.Add($"Platform '{key}' is not in the manifest.");
            }
        }

        IReadOnlyList<IReadOnlyList<PlatformKey>> keyWaves = selectedKeys.Count > 0
            ? graph.GetBuildWaves(validSelectedKeys, includeDependencies)
            : graph.GetBuildWaves();

        IEnumerable<PlatformKey> buildOrder = keyWaves.SelectMany(wave => wave);
        List<BuildStep> steps = [];

        foreach (PlatformKey key in buildOrder)
        {
            PlatformEntry platform = graph.Platforms[key];
            string dockerfilePath = manifestFile.GetDockerfilePath(platform.ImagePlatform);
            string? buildContextPath = Path.GetDirectoryName(dockerfilePath);

            if (!File.Exists(dockerfilePath) || buildContextPath is null)
            {
                errors.Add($"Dockerfile for platform '{key}' was not found: '{dockerfilePath}'.");
                continue;
            }

            ImageReference[] tags = [.. platform.GetPlatformReferences()];
            BuildStep step = new(
                Key: key,
                Platform: platform.ImagePlatform.Platform,
                DockerfilePath: dockerfilePath,
                BuildContextPath: buildContextPath,
                Tags: tags);

            steps.Add(step);
        }

        if (errors.Count > 0)
        {
            string errorList = string.Join(Environment.NewLine, errors);
            throw new InvalidOperationException($"""
                Failed to create build plan:
                {errorList}
                """);
        }

        return new BuildPlan(steps);
    }
}

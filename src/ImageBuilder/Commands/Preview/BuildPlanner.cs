// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public static class BuildPlanner
{
    public static BuildPlan CreatePlan(
        LoadedManifest loadedManifest,
        IReadOnlyList<PlatformKey> selectedKeys,
        bool includeDependencies)
    {
        DependencyGraph graph = loadedManifest.Manifest.CreateDependencyGraph();

        IReadOnlyList<IReadOnlyList<PlatformKey>> keyWaves = selectedKeys.Count > 0
            ? graph.GetBuildWaves(selectedKeys, includeDependencies)
            : graph.GetBuildWaves();

        List<BuildWave> waves = new(keyWaves.Count);
        List<string> errors = [];

        foreach (IReadOnlyList<PlatformKey> keyWave in keyWaves)
        {
            List<BuildStep> steps = new(keyWave.Count);

            foreach (PlatformKey key in keyWave)
            {
                PlatformEntry platform = graph.Platforms[key];
                string dockerfilePath = loadedManifest.ResolvePath(platform.ImagePlatform.DockerfilePath);
                string? buildContextPath = Path.GetDirectoryName(dockerfilePath);

                if (!File.Exists(dockerfilePath) || buildContextPath is null)
                {
                    errors.Add($"Dockerfile for platform '{key}' was not found: '{dockerfilePath}'.");
                    continue;
                }

                ImageReference[] tags = [.. platform.GetPlatformReferences()];
                BuildStep step = new(
                    key,
                    platform.ImagePlatform.Platform,
                    dockerfilePath,
                    buildContextPath,
                    Array.AsReadOnly(tags));

                steps.Add(step);
            }

            waves.Add(new BuildWave(steps.AsReadOnly()));
        }

        if (errors.Count > 0)
        {
            string errorList = string.Join(Environment.NewLine, errors);
            throw new InvalidOperationException($"""
                Failed to create build plan:
                {errorList}
                """);
        }

        return new BuildPlan(waves.AsReadOnly());
    }
}

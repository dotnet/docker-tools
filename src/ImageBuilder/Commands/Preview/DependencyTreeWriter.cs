// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Linq;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal static class DependencyTreeWriter
{
    public static void Write(
        TextWriter output,
        DependencyGraph dependencyGraph,
        Func<PlatformKey, bool> shouldInclude,
        Func<PlatformKey, string> formatNode)
    {
        foreach (PlatformKey rootKey in dependencyGraph.GetRoots().Where(shouldInclude))
        {
            output.WriteLine(formatNode(rootKey));
            WriteDependents(rootKey, indent: "");
        }

        void WriteDependents(PlatformKey platformKey, string indent)
        {
            PlatformKey[] dependents = dependencyGraph.Dependents[platformKey]
                .Where(shouldInclude)
                .ToArray();

            for (int i = 0; i < dependents.Length; i++)
            {
                bool isLast = i == dependents.Length - 1;
                string branch = isLast ? "└── " : "├── ";
                string childIndent = isLast ? "    " : "│   ";

                output.WriteLine($"{indent}{branch}{formatNode(dependents[i])}");
                WriteDependents(dependents[i], indent + childIndent);
            }
        }
    }
}

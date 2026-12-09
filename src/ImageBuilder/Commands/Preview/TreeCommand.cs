// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal sealed class TreeCommand(TextWriter output) : ICommand
{
    private static readonly Argument<string> ManifestArgument = new("Manifest")
    {
        Description = "Path to the manifest file"
    };

    private readonly TextWriter _output = output;

    public Command GetCliCommand()
    {
        Command command = new("tree", "Prints the platform dependency graph of a V2 manifest as a tree (preview)")
        {
            ManifestArgument
        };

        command.SetAction(parseResult =>
        {
            string manifestFilePath = parseResult.GetRequiredValue(ManifestArgument);

            ManifestFile manifestFile = ManifestSerializer.Load(manifestFilePath);
            DependencyGraph graph = manifestFile.Manifest.CreateDependencyGraph();

            WriteTree(graph);
        });

        return command;
    }

    private void WriteTree(DependencyGraph graph)
    {
        foreach (PlatformKey rootKey in graph.GetRoots())
        {
            _output.WriteLine(rootKey);
            WriteDependents(rootKey, indent: "");
        }

        void WriteDependents(PlatformKey platformKey, string indent)
        {
            IReadOnlyList<PlatformKey> dependents = graph.Dependents[platformKey];
            for (int i = 0; i < dependents.Count; i++)
            {
                bool isLast = i == dependents.Count - 1;
                string branch = isLast ? "└── " : "├── ";
                string childIndent = isLast ? "    " : "│   ";

                _output.WriteLine($"{indent}{branch}{dependents[i]}");
                WriteDependents(dependents[i], indent + childIndent);
            }
        }
    }
}

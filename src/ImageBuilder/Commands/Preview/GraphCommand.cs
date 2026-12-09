// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Microsoft.DotNet.ImageBuilder.Models.V2.Projections;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

public class GraphCommand(TextWriter output) : ICommand
{
    private static readonly Argument<string> ManifestArgument = new("Manifest")
    {
        Description = "Path to the manifest file"
    };

    private static readonly Option<MermaidFlowchartDirection> DirectionOption = new("--direction")
    {
        Description = "The direction of the flowchart: TD (top to bottom) or LR (left to right)",
        DefaultValueFactory = _ => MermaidFlowchartDirection.TD
    };

    private readonly TextWriter _output = output;

    public Command GetCliCommand()
    {
        Command command = new("graph", "Prints the platform dependency graph of a V2 manifest as a Mermaid flowchart (preview)")
        {
            ManifestArgument,
            DirectionOption
        };

        command.SetAction(parseResult =>
        {
            string manifestFilePath = parseResult.GetRequiredValue(ManifestArgument);
            MermaidFlowchartDirection direction = parseResult.GetValue(DirectionOption);

            ManifestFile manifestFile = ManifestSerializer.Load(manifestFilePath);
            DependencyGraph graph = manifestFile.Manifest.CreateDependencyGraph();
            IEnumerable<PlatformKey> platformKeys = graph.Dependents.Keys;

            _output.WriteMermaidFlowchart(platformKeys, platformKey => graph.Dependents[platformKey], direction);
        });

        return command;
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using Microsoft.DotNet.ImageBuilder.Models.V2;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal sealed class MergeCommand(TextWriter output) : ICommand
{
    private static readonly Option<string> InputOption = new("--input")
    {
        Description = "Directory containing the V2 image artifact details JSON files to merge",
        Required = true,
    };

    private static readonly Option<string> OutputOption = new("--output")
    {
        Description = "Path to write the merged image artifact details file",
        Required = true,
    };

    private readonly TextWriter _output = output;

    public Command GetCliCommand()
    {
        Command command = new(name: "merge", description: "Merges multiple ImageArtifactDetails JSON files (preview)")
        {
            InputOption,
            OutputOption
        };

        command.SetAction(parseResult =>
        {
            string inputDirectoryPath = parseResult.GetRequiredValue(InputOption);
            string outputFilePath = parseResult.GetRequiredValue(OutputOption);
            Execute(inputDirectoryPath: inputDirectoryPath, outputFilePath: outputFilePath);
        });

        return command;
    }

    private void Execute(string inputDirectoryPath, string outputFilePath)
    {
        string[] inputFilePaths = ImageArtifactDetailsSerializer.FindJsonFiles(inputDirectoryPath);

        _output.WriteLine("Merging files:");
        foreach (string inputFilePath in inputFilePaths)
        {
            _output.WriteLine($"- {inputFilePath}");
        }

        IEnumerable<ImageArtifactDetails> artifactDetails = inputFilePaths.Select(ImageArtifactDetailsSerializer.Load);
        ImageArtifactDetails mergedArtifactDetails = ImageArtifactDetails.Merge(artifactDetails);
        FileInfo writtenFile = ImageArtifactDetailsSerializer.Save(mergedArtifactDetails, outputFilePath);

        _output.WriteLine($"Wrote {writtenFile.Length} bytes to {writtenFile.FullName}");
    }
}

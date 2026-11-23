// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal enum MermaidFlowchartDirection
{
    TD,
    LR,
}

internal static class MermaidFlowchart
{
    extension(TextWriter output)
    {
        public void WriteMermaidFlowchart<T>(
            IEnumerable<T> nodes,
            Func<T, IReadOnlyList<T>> getChildren,
            MermaidFlowchartDirection direction)
            where T : notnull
        {
            Dictionary<T, string> ids = [];

            output.WriteLine($"flowchart {direction}");

            foreach (T node in nodes)
            {
                string id = $"n{ids.Count}";
                ids.Add(node, id);
                output.WriteLine($"{id}[\"{node}\"]");
            }

            foreach ((T node, string id) in ids)
            {
                foreach (T child in getChildren(node))
                {
                    output.WriteLine($"{id} --> {ids[child]}");
                }
            }
        }
    }
}

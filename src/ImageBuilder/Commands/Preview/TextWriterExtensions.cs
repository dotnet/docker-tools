// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview;

internal static class TextWriterExtensions
{
    extension(TextWriter output)
    {
        public void WriteTree<T>(IEnumerable<T> roots, Func<T, IReadOnlyList<T>> getChildren)
        {
            foreach (T root in roots)
            {
                output.WriteLine(root);
                WriteChildren(root, indent: "");
            }

            void WriteChildren(T node, string indent)
            {
                IReadOnlyList<T> children = getChildren(node);
                for (int i = 0; i < children.Count; i++)
                {
                    bool isLast = i == children.Count - 1;
                    string branch = isLast ? "└── " : "├── ";
                    string childIndent = isLast ? "    " : "│   ";

                    output.WriteLine($"{indent}{branch}{children[i]}");
                    WriteChildren(children[i], indent + childIndent);
                }
            }
        }
    }
}

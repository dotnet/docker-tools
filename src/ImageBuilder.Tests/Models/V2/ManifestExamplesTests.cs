// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using Microsoft.DotNet.ImageBuilder.Models.V2;
using Shouldly;

namespace Microsoft.DotNet.ImageBuilder.Tests.Models.V2;

[TestClass]
public sealed class ManifestExamplesTests
{
    private static readonly string ExamplesDirectory = Path.Combine(AppContext.BaseDirectory, "Examples");

    [TestMethod]
    [DataRow("Tree")]
    public void Load_Example_Succeeds(string example)
    {
        string manifestPath = Path.Combine(ExamplesDirectory, example, "manifest.json");
        ManifestFile manifestFile = ManifestSerializer.Load(manifestPath);
        manifestFile.Manifest.Repos.ShouldNotBeEmpty();
    }
}

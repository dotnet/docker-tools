// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Valleysoft.DockerfileModel;
using Valleysoft.DockerfileModel.Tokens;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal readonly record struct DockerfileBaseImage(
    string CanonicalReference,
    string BuildReference,
    string Platform);

internal static class DockerfileBaseImageParser
{
    public static IReadOnlyList<DockerfileBaseImage> Parse(
        string dockerfileContent,
        string targetPlatform,
        IReadOnlyDictionary<string, string> manifestBuildArgs,
        IReadOnlyDictionary<string, string> cliBuildArgOverrides,
        string? buildPlatform = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dockerfileContent);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPlatform);
        ArgumentNullException.ThrowIfNull(manifestBuildArgs);
        ArgumentNullException.ThrowIfNull(cliBuildArgOverrides);

        Dockerfile dockerfile = Dockerfile.Parse(dockerfileContent);

        Dictionary<string, string?> canonicalArgs = CreateArgOverrides(
            targetPlatform: targetPlatform,
            buildPlatform: buildPlatform,
            manifestBuildArgs: manifestBuildArgs,
            cliBuildArgOverrides: null);

        Dictionary<string, string?> buildArgs = CreateArgOverrides(
            targetPlatform: targetPlatform,
            buildPlatform: buildPlatform,
            manifestBuildArgs: manifestBuildArgs,
            cliBuildArgOverrides: cliBuildArgOverrides);

        DockerfileAnalysis buildAnalysis = dockerfile.Analyze(buildArgs);
        ValidateAnalysis(buildAnalysis);

        DockerfileAnalysis canonicalAnalysis = dockerfile.Analyze(canonicalArgs);

        Dictionary<(Instruction Instruction, Token OperandToken), string> canonicalReferences = [];
        foreach (DockerfileReference canonicalReference in canonicalAnalysis.ExternalImages)
        {
            if (!string.IsNullOrWhiteSpace(canonicalReference.ResolvedValue))
            {
                canonicalReferences[(canonicalReference.Instruction, canonicalReference.OperandToken)] =
                    ImageName.Normalize(canonicalReference.ResolvedValue);
            }
        }

        List<DockerfileBaseImage> baseImages = [];
        HashSet<(string BuildReference, string Platform)> seenReferences = [];

        foreach (DockerfileReference buildReference in buildAnalysis.ExternalImages)
        {
            if (string.IsNullOrWhiteSpace(buildReference.ResolvedValue))
            {
                continue;
            }

            string normalizedBuildReference = ImageName.Normalize(buildReference.ResolvedValue);
            string normalizedCanonicalReference =
                canonicalReferences.TryGetValue(
                    (buildReference.Instruction, buildReference.OperandToken),
                    out string? canonicalValue)
                ? canonicalValue
                : normalizedBuildReference;

            string pullPlatform = GetPullPlatform(
                dockerfile: dockerfile,
                reference: buildReference,
                buildArgs: buildArgs,
                defaultPlatform: targetPlatform);

            if (seenReferences.Add((normalizedBuildReference, pullPlatform)))
            {
                baseImages.Add(new DockerfileBaseImage(
                    CanonicalReference: normalizedCanonicalReference,
                    BuildReference: normalizedBuildReference,
                    Platform: pullPlatform));
            }
        }

        return baseImages;
    }

    private static Dictionary<string, string?> CreateArgOverrides(
        string targetPlatform,
        string? buildPlatform,
        IReadOnlyDictionary<string, string> manifestBuildArgs,
        IReadOnlyDictionary<string, string>? cliBuildArgOverrides)
    {
        Dictionary<string, string?> overrides = [with(StringComparer.Ordinal)];

        AddPlatformArgs(overrides, prefix: "TARGET", platform: targetPlatform);

        if (!string.IsNullOrWhiteSpace(buildPlatform))
        {
            AddPlatformArgs(overrides, prefix: "BUILD", platform: buildPlatform);
        }

        foreach ((string key, string value) in manifestBuildArgs)
        {
            overrides[key] = value;
        }

        if (cliBuildArgOverrides is not null)
        {
            foreach ((string key, string value) in cliBuildArgOverrides)
            {
                overrides[key] = value;
            }
        }

        return overrides;
    }

    private static void AddPlatformArgs(
        Dictionary<string, string?> overrides,
        string prefix,
        string platform)
    {
        string[] platformParts = platform.Split('/', StringSplitOptions.RemoveEmptyEntries);
        overrides[$"{prefix}PLATFORM"] = platform;
        if (platformParts.Length > 0)
        {
            overrides[$"{prefix}OS"] = platformParts[0];
        }

        if (platformParts.Length > 1)
        {
            overrides[$"{prefix}ARCH"] = platformParts[1];
        }

        overrides[$"{prefix}VARIANT"] = platformParts.Length > 2 ? platformParts[2] : string.Empty;
    }

    private static void ValidateAnalysis(DockerfileAnalysis analysis)
    {
        List<string> errors = [];

        foreach (DockerfileReference unresolvedReference in analysis.UnresolvedReferences)
        {
            string diagnosticDetails = FormatDiagnostics(unresolvedReference.Diagnostics);
            errors.Add(string.IsNullOrEmpty(diagnosticDetails)
                ? $"Unresolved base image reference '{unresolvedReference.OriginalText}'."
                : $"Unresolved base image reference '{unresolvedReference.OriginalText}': {diagnosticDetails}");
        }

        foreach (DockerfileReference reference in analysis.References)
        {
            if (reference.Classification == DockerfileReferenceClassification.Invalid)
            {
                string diagnosticDetails = FormatDiagnostics(reference.Diagnostics);
                errors.Add(string.IsNullOrEmpty(diagnosticDetails)
                    ? $"Invalid base image reference '{reference.OriginalText}'."
                    : $"Invalid base image reference '{reference.OriginalText}': {diagnosticDetails}");
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidDataException(
                $"Failed to analyze Dockerfile base images:{Environment.NewLine}{string.Join(Environment.NewLine, errors)}");
        }
    }

    private static string FormatDiagnostics(IReadOnlyList<AnalysisDiagnostic> diagnostics) =>
        string.Join("; ", diagnostics.Select(diagnostic => diagnostic.Message));

    private static string GetPullPlatform(
        Dockerfile dockerfile,
        DockerfileReference reference,
        Dictionary<string, string?> buildArgs,
        string defaultPlatform)
    {
        if (reference.Instruction is not FromInstruction fromInstruction
            || fromInstruction.PlatformToken is null)
        {
            return defaultPlatform;
        }

        Dictionary<string, string?> globalVariables = CreateGlobalVariables(dockerfile, buildArgs);
        string? resolvedPlatform = fromInstruction.PlatformToken.ResolveVariables(
            dockerfile.EscapeChar,
            globalVariables,
            new ResolutionOptions { RemoveEscapeCharacters = true });

        if (string.IsNullOrWhiteSpace(resolvedPlatform))
        {
            return defaultPlatform;
        }

        return resolvedPlatform;
    }

    private static Dictionary<string, string?> CreateGlobalVariables(
        Dockerfile dockerfile,
        Dictionary<string, string?> buildArgs)
    {
        Dictionary<string, string?> variables = [with(StringComparer.Ordinal)];

        foreach (DockerfileConstruct construct in dockerfile.Items)
        {
            if (construct is FromInstruction)
            {
                break;
            }

            if (construct is not ArgInstruction argInstruction)
            {
                continue;
            }

            foreach (IKeyValuePair argPair in argInstruction.Args)
            {
                if (argPair is ArgDeclaration arg && arg.ValueToken is not null)
                {
                    variables[arg.Name] = arg.ValueToken.ResolveVariables(
                        dockerfile.EscapeChar,
                        variables,
                        new ResolutionOptions { RemoveEscapeCharacters = true });
                }
            }
        }

        foreach ((string key, string? value) in buildArgs)
        {
            variables[key] = value;
        }

        return variables;
    }
}

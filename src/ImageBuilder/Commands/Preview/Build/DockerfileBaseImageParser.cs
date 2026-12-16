// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using Valleysoft.DockerfileModel;
using Valleysoft.DockerfileModel.Tokens;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

internal readonly record struct DockerfileBaseImage(
    string CanonicalReference,
    string BuildReference,
    string Platform)
{
    public bool IsRedirected => CanonicalReference != BuildReference;
}

internal static class DockerfileBaseImageParser
{
    public static Result<DockerfileBaseImage[], string[]> Parse(
        string dockerfileContent,
        string targetPlatform,
        IReadOnlyDictionary<string, string> manifestBuildArgs,
        IReadOnlyDictionary<string, string> cliBuildArgOverrides,
        string? buildPlatform = null)
    {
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

        return AnalyzeReferences(dockerfile, buildArgs)
            .Combine(AnalyzeReferences(dockerfile, canonicalArgs),
                (buildAnalysis, canonicalAnalysis) => ExtractBaseImages(
                    dockerfile: dockerfile,
                    buildAnalysis: buildAnalysis,
                    canonicalAnalysis: canonicalAnalysis,
                    buildArgs: buildArgs,
                    targetPlatform: targetPlatform))
            .MapError(errors => errors.Distinct().ToArray());
    }

    private static DockerfileBaseImage[] ExtractBaseImages(
        Dockerfile dockerfile,
        DockerfileAnalysis buildAnalysis,
        DockerfileAnalysis canonicalAnalysis,
        Dictionary<string, string?> buildArgs,
        string targetPlatform)
    {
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

        return baseImages.ToArray();
    }

    private static Dictionary<string, string?> CreateArgOverrides(
        string targetPlatform,
        string? buildPlatform,
        IReadOnlyDictionary<string, string> manifestBuildArgs,
        IReadOnlyDictionary<string, string>? cliBuildArgOverrides)
    {
        Dictionary<string, string?> overrides = [];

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

    // Populates the 8 predefined global-scope platform ARGs documented by Docker/BuildKit:
    // https://docs.docker.com/reference/dockerfile/#automatic-platform-args-in-the-global-scope
    //
    // Expected formatting examples:
    //   platform = "linux/amd64",   prefix = "TARGET" -> TARGETPLATFORM="linux/amd64",   TARGETOS="linux",   TARGETARCH="amd64", TARGETVARIANT=""
    //   platform = "linux/arm/v7",  prefix = "TARGET" -> TARGETPLATFORM="linux/arm/v7",  TARGETOS="linux",   TARGETARCH="arm",   TARGETVARIANT="v7"
    //   platform = "windows/amd64", prefix = "BUILD"  -> BUILDPLATFORM="windows/amd64",  BUILDOS="windows",  BUILDARCH="amd64",  BUILDVARIANT=""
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

    private static Result<DockerfileAnalysis, string[]> AnalyzeReferences(
        Dockerfile dockerfile,
        Dictionary<string, string?> argOverrides)
    {
        DockerfileAnalysis analysis = dockerfile.Analyze(argOverrides);
        List<string> errors = [];

        foreach (DockerfileReference unresolvedReference in analysis.UnresolvedReferences)
        {
            errors.Add(FormatReferenceError(kind: "Unresolved", reference: unresolvedReference));
        }

        foreach (DockerfileReference reference in analysis.References)
        {
            if (reference.Classification == DockerfileReferenceClassification.Invalid)
            {
                errors.Add(FormatReferenceError(kind: "Invalid", reference: reference));
            }
        }

        return errors.Count > 0
            ? errors.ToArray()
            : analysis;
    }

    private static string FormatReferenceError(string kind, DockerfileReference reference)
    {
        string diagnosticDetails = string.Join("; ", reference.Diagnostics.Select(diagnostic => diagnostic.Message));
        return string.IsNullOrEmpty(diagnosticDetails)
            ? $"{kind} base image reference '{reference.OriginalText}'."
            : $"{kind} base image reference '{reference.OriginalText}': {diagnosticDetails}";
    }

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
        string? expandedPlatform = fromInstruction.PlatformToken.ResolveVariables(
            dockerfile.EscapeChar,
            globalVariables,
            new ResolutionOptions { RemoveEscapeCharacters = true });

        return string.IsNullOrWhiteSpace(expandedPlatform)
            ? defaultPlatform
            : expandedPlatform;
    }

    private static Dictionary<string, string?> CreateGlobalVariables(
        Dockerfile dockerfile,
        Dictionary<string, string?> buildArgs)
    {
        Dictionary<string, string?> variables = [];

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

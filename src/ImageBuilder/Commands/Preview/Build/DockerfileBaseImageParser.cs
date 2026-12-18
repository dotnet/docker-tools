// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using Valleysoft.DockerfileModel;
using Valleysoft.DockerfileModel.Tokens;

namespace Microsoft.DotNet.ImageBuilder.Commands.Preview.Build;

public readonly record struct DockerfileBaseImage(
    string Reference,
    string Platform);

public sealed record BaseImageParseError(string[] Errors);

public static class DockerfileBaseImageParser
{
    public static Result<DockerfileBaseImage[], BaseImageParseError> Parse(
        string dockerfileContent,
        string targetPlatform,
        IReadOnlyDictionary<string, string> buildArgs,
        string? buildPlatform = null)
    {
        Dockerfile dockerfile = Dockerfile.Parse(dockerfileContent);

        Dictionary<string, string?> argOverrides = CreateArgOverrides(
            targetPlatform: targetPlatform,
            buildPlatform: buildPlatform,
            buildArgs: buildArgs);

        DockerfileAnalysis analysis = dockerfile.Analyze(argOverrides);
        List<string> errors = CollectReferenceErrors(analysis);

        Dictionary<string, string?> globalVariables = CreateGlobalVariables(
            dockerfile: dockerfile,
            buildArgs: buildArgs,
            targetPlatform: targetPlatform,
            buildPlatform: buildPlatform);

        DockerfileBaseImage[] baseImages = ExtractBaseImages(
            dockerfile: dockerfile,
            analysis: analysis,
            globalVariables: globalVariables,
            targetPlatform: targetPlatform,
            errors: errors);

        return errors.Count > 0
            ? new BaseImageParseError(errors.Distinct().ToArray())
            : baseImages;
    }

    private static DockerfileBaseImage[] ExtractBaseImages(
        Dockerfile dockerfile,
        DockerfileAnalysis analysis,
        Dictionary<string, string?> globalVariables,
        string targetPlatform,
        List<string> errors)
    {
        List<DockerfileBaseImage> baseImages = [];
        HashSet<(string Reference, string Platform)> seenReferences = [];

        foreach (DockerfileReference externalReference in analysis.ExternalImages)
        {
            if (string.IsNullOrWhiteSpace(externalReference.ResolvedValue))
            {
                continue;
            }

            string normalizedReference = ImageName.Normalize(externalReference.ResolvedValue);
            string? pullPlatform = GetPullPlatform(
                dockerfile: dockerfile,
                reference: externalReference,
                globalVariables: globalVariables,
                defaultPlatform: targetPlatform,
                errors: errors);

            if (pullPlatform is null)
            {
                continue;
            }

            if (seenReferences.Add((normalizedReference, pullPlatform)))
            {
                baseImages.Add(new DockerfileBaseImage(
                    Reference: normalizedReference,
                    Platform: pullPlatform));
            }
        }

        return baseImages.ToArray();
    }

    private static Dictionary<string, string?> CreateArgOverrides(
        string targetPlatform,
        string? buildPlatform,
        IReadOnlyDictionary<string, string> buildArgs)
    {
        Dictionary<string, string?> overrides = [];

        AddPlatformArgs(overrides, prefix: "TARGET", platform: targetPlatform);

        if (!string.IsNullOrWhiteSpace(buildPlatform))
        {
            AddPlatformArgs(overrides, prefix: "BUILD", platform: buildPlatform);
        }

        foreach ((string key, string value) in buildArgs)
        {
            overrides[key] = value;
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

    private static List<string> CollectReferenceErrors(DockerfileAnalysis analysis)
    {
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

        return errors;
    }

    private static string FormatReferenceError(string kind, DockerfileReference reference)
    {
        string diagnosticDetails = string.Join("; ", reference.Diagnostics.Select(diagnostic => diagnostic.Message));
        return string.IsNullOrEmpty(diagnosticDetails)
            ? $"{kind} base image reference '{reference.OriginalText}'."
            : $"{kind} base image reference '{reference.OriginalText}': {diagnosticDetails}";
    }

    private static string? GetPullPlatform(
        Dockerfile dockerfile,
        DockerfileReference reference,
        Dictionary<string, string?> globalVariables,
        string defaultPlatform,
        List<string> errors)
    {
        if (reference.Instruction is not FromInstruction fromInstruction)
        {
            return defaultPlatform;
        }

        if (fromInstruction.PlatformToken is null)
        {
            return defaultPlatform;
        }

        int initialErrorCount = errors.Count;
        FindUndefinedPlatformVariables(
            fromInstruction.PlatformToken,
            fromInstruction.PlatformToken.ToString(),
            globalVariables,
            errors);

        if (errors.Count > initialErrorCount)
        {
            return null;
        }

        string? expandedPlatform = fromInstruction.PlatformToken.ResolveVariables(
            dockerfile.EscapeChar,
            globalVariables,
            new ResolutionOptions { RemoveEscapeCharacters = true });

        if (!IsValidPlatformString(expandedPlatform))
        {
            errors.Add(
                $"Invalid '--platform={fromInstruction.PlatformToken}' value '{expandedPlatform ?? string.Empty}'.");
            return null;
        }

        return expandedPlatform;
    }

    // ResolveVariables replaces undefined variables with empty strings, so verify referenced
    // variables are defined before expanding FROM --platform.
    private static void FindUndefinedPlatformVariables(
        AggregateToken token,
        string platformText,
        Dictionary<string, string?> globalVariables,
        List<string> errors)
    {
        foreach (Token childToken in token.Tokens)
        {
            if (childToken is VariableRefToken variableRef)
            {
                CheckPlatformVariableRef(variableRef, platformText, globalVariables, errors);
            }
            else if (childToken is AggregateToken childAggregate)
            {
                FindUndefinedPlatformVariables(childAggregate, platformText, globalVariables, errors);
            }
        }
    }

    private static void CheckPlatformVariableRef(
        VariableRefToken variableRef,
        string platformText,
        Dictionary<string, string?> globalVariables,
        List<string> errors)
    {
        bool isDefined = globalVariables.TryGetValue(variableRef.VariableName, out string? value);

        if (string.IsNullOrEmpty(variableRef.Modifier))
        {
            if (!isDefined)
            {
                errors.Add(
                    $"Unresolved platform variable '{variableRef.VariableName}' in '--platform={platformText}'.");
            }

            return;
        }

        if (variableRef.ModifierValueToken is null)
        {
            return;
        }

        // Only validate variables inside the modifier expression when Docker evaluates that branch:
        //   ${VAR-default}  / ${VAR:-default} -> evaluated when VAR is unset (or empty for ':-')
        //   ${VAR+alt}      / ${VAR:+alt}     -> evaluated when VAR is set (and non-empty for ':+')
        bool isModifierBranchTaken = variableRef.Modifier switch
        {
            "-" => !isDefined,
            ":-" => !isDefined || string.IsNullOrEmpty(value),
            "+" => isDefined,
            ":+" => isDefined && !string.IsNullOrEmpty(value),
            _ => false,
        };

        if (isModifierBranchTaken)
        {
            FindUndefinedPlatformVariables(variableRef.ModifierValueToken, platformText, globalVariables, errors);
        }
    }

    private static bool IsValidPlatformString(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform))
        {
            return false;
        }

        string[] segments = platform.Split('/');
        bool hasValidSegmentCount = segments.Length is >= 1 and <= 3;
        return hasValidSegmentCount && segments.All(segment => !string.IsNullOrWhiteSpace(segment));
    }

    private static Dictionary<string, string?> CreateGlobalVariables(
        Dockerfile dockerfile,
        IReadOnlyDictionary<string, string> buildArgs,
        string targetPlatform,
        string? buildPlatform)
    {
        Dictionary<string, string?> variables = [];

        AddPlatformArgs(variables, prefix: "TARGET", platform: targetPlatform);

        if (!string.IsNullOrWhiteSpace(buildPlatform))
        {
            AddPlatformArgs(variables, prefix: "BUILD", platform: buildPlatform);
        }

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
                if (argPair is not ArgDeclaration arg)
                {
                    continue;
                }

                if (buildArgs.TryGetValue(arg.Name, out string? overrideValue))
                {
                    variables[arg.Name] = overrideValue;
                }
                else if (arg.ValueToken is not null)
                {
                    variables[arg.Name] = arg.ValueToken.ResolveVariables(
                        dockerfile.EscapeChar,
                        variables,
                        new ResolutionOptions { RemoveEscapeCharacters = true });
                }
            }
        }

        return variables;
    }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AgentEval.Results.Json;
using AgentEval.Results.Runs;
using AgentEval.Results.Schemas;

namespace AgentEval.Results.Checkpoints;

/// <summary>A bounded, versioned planning recipe. Its exact input bytes identify the declared policy, not trusted evidence.</summary>
public sealed class CheckpointTemplate
{
    private readonly byte[] _bytes;
    internal CheckpointTemplate(byte[] bytes, string reference, string version)
    {
        _bytes = bytes;
        Ref = reference;
        Version = version;
        Digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    /// <summary>The explicit template reference.</summary>
    public string Ref { get; }
    /// <summary>The exact declared template version.</summary>
    public string Version { get; }
    /// <summary>SHA-256 of the original UTF-8 bytes; no normalization is implicit.</summary>
    public string Digest { get; }
    /// <summary>A detached representation of the validated recipe.</summary>
    public JsonObject ToJson() => AefJsonReader.ParseDocument(_bytes);
    /// <summary>A detached copy of the original recipe.</summary>
    public byte[] ToBytes() => (byte[])_bytes.Clone();
}

/// <summary>Reads the external AgentEval checkpoint-template configuration without resolving paths or invoking a target.</summary>
public interface ICheckpointTemplateReader
{
    /// <summary>Validates strict bounded JSON and the existing canonical lane, suite, execution and limit contracts.</summary>
    CheckpointTemplate Read(ReadOnlyMemory<byte> bytes);
}

/// <summary>Validates template configuration by composing the existing AEF writer schemas; it is not another rule evaluator.</summary>
public sealed class CheckpointTemplateReader : ICheckpointTemplateReader
{
    /// <summary>Maximum original template size.</summary>
    public const int MaxBytes = 1 << 20;

    /// <inheritdoc />
    public CheckpointTemplate Read(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw Bad("template exceeds 1 MiB");
        JsonObject root;
        try { root = AefJsonReader.ParseDocument(bytes.Span); }
        catch (AefReadException error) { throw Bad(error.Message); }
        Members(root, "schemaVersion", "ref", "version", "description", "lanes", "ruleSources", "suites", "execution", "limits", "comparisonOnlyLanes");
        if (AefNode.String(root["schemaVersion"]) != "1.0") throw Bad("unsupported template schemaVersion");
        var reference = AefNode.String(root["ref"]) ?? throw Bad("missing template ref");
        var version = AefNode.String(root["version"]) ?? throw Bad("missing exact template version");
        var identity = new JsonObject { ["ref"] = reference, ["version"] = version };
        Validate("checkpoint#/properties/template", identity);
        if (root["description"] is { } description && (AefNode.String(description) is not { Length: <= 4096 } text || string.IsNullOrWhiteSpace(text)))
            throw Bad("description must be nonblank text of at most 4096 characters");
        if (root["lanes"] is not JsonArray { Count: > 0 and <= 64 } lanes || lanes.Any(n => n is not JsonObject))
            throw Bad("lanes must contain 1..64 explicit lane objects");
        var names = lanes.Select(n => AefNode.String(n!["lane"]) ?? "").ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length) throw Bad("lane names must be unique");
        foreach (var lane in lanes.Cast<JsonObject>())
        {
            if (lane["runs"] is not JsonArray { Count: 0 }) throw Bad("template lanes declare empty runs; evidence is adopted separately");
            var requirements = AefNode.Strings(lane["requirements"]).ToArray();
            if (requirements.Distinct(StringComparer.Ordinal).Count() != requirements.Length) throw Bad("requirement IDs must be unique within a lane");
        }
        if (root["ruleSources"] is not JsonObject sources || sources.Count != names.Length || !sources.Select(x => x.Key).ToHashSet(StringComparer.Ordinal).SetEquals(names))
            throw Bad("each lane requires exactly one explicit rule source");
        foreach (var source in sources) Validate("checkpoint#/properties/template", source.Value);
        if (root["comparisonOnlyLanes"] is { } only)
        {
            if (only is not JsonArray list || list.Count > 64 || list.Any(n => AefNode.String(n) is null)) throw Bad("comparisonOnlyLanes must be a bounded list of lane names");
            var declared = list.Select(n => AefNode.String(n)!).ToArray();
            if (declared.Distinct(StringComparer.Ordinal).Count() != declared.Length || declared.Any(n => !names.Contains(n, StringComparer.Ordinal)))
                throw Bad("comparison-only names must be distinct existing lanes");
            if (lanes.Cast<JsonObject>().Any(l => declared.Contains(AefNode.String(l["lane"])!, StringComparer.Ordinal) && AefNode.String(l["rule"]?["kind"]) == "threshold"))
                throw Bad("a comparison-only lane cannot invent a pass threshold");
        }
        if (root["execution"] is not JsonObject execution) throw Bad("missing explicit execution defaults");
        Members(execution, "contentCapture", "targetMode", "isolation", "provider", "credentialRefs", "runnerSelector", "zone");
        // Validation placeholders are never emitted as a plan or evidence about an evaluated subject.
        var subject = new JsonObject
        {
            ["ref"] = "agent:template-validation", ["version"] = "template-validation",
            ["image"] = "sha256:" + new string('0', 64)
        };
        Validate("checkpoint", new JsonObject
        {
            ["schemaVersion"] = "1.0", ["checkpointId"] = "template-validation", ["template"] = identity,
            ["subject"] = subject.DeepClone(), ["lanes"] = lanes.DeepClone(), ["state"] = "draft", ["outcome"] = null
        });
        var plan = new JsonObject
        {
            ["schemaVersion"] = "1.0", ["planId"] = "template-validation", ["subject"] = subject,
            ["suites"] = root["suites"]?.DeepClone(), ["limits"] = root["limits"]?.DeepClone()
        };
        foreach (var field in execution) plan.Add(field.Key, field.Value?.DeepClone());
        Validate("run-plan", plan);
        var suites = plan["suites"]!.AsArray().Cast<JsonObject>().ToArray();
        if (suites.GroupBy(s => (AefNode.String(s["ref"]), AefNode.String(s["version"]))).Any(g => g.Count() > 1))
            throw Bad("a Runner plan cannot name the same exact suite twice");
        if (suites.Any(s => AefNode.String(s["lane"]) is not { } lane || !names.Contains(lane, StringComparer.Ordinal)))
            throw Bad("suites[].lane must name an existing checkpoint lane");
        if (names.Any(name => !suites.Any(s => AefNode.String(s["lane"]) == name)))
            throw Bad("each checkpoint lane requires an exact planned suite");
        return new(bytes.ToArray(), reference, version);
    }

    internal static void Validate(string schema, JsonNode? node)
    {
        if (AefSchemas.Writer.Validate(schema, node) is { } problem) throw Bad(problem);
    }

    private static void Members(JsonObject obj, params string[] allowed)
    {
        if (obj.Any(x => !allowed.Contains(x.Key, StringComparer.Ordinal))) throw Bad("unknown configuration field");
    }

    internal static FormatException Bad(string actual) => new(
        "Expected: an explicit bounded checkpoint template with exact policy, suite and execution identity. Actual: " + actual +
        ". Suggestions: correct the indicated field, declare its source and use the canonical AEF rule/plan fields. Because: planning must not infer policy, evidence or target capabilities.");
}

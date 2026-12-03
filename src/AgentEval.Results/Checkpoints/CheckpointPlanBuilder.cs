// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AgentEval.Results.Json;
using AgentEval.Results.Requirements;
using AgentEval.Results.Runs;

namespace AgentEval.Results.Checkpoints;

/// <summary>A host-resolved subject declaration. Alias authority and use-time guards belong to the calling planning service.</summary>
public sealed record CheckpointPlanningSubject
{
    /// <summary>Exact typed subject reference.</summary>
    public required string Ref { get; init; }
    /// <summary>Resolved immutable version; never latest.</summary>
    public required string Version { get; init; }
    /// <summary>The original requested version or alias, when resolution is recorded.</summary>
    public string? ResolvedFrom { get; init; }
    /// <summary>Explicit resolution time, required when ResolvedFrom is present.</summary>
    public AefTime? ResolvedAt { get; init; }
    /// <summary>Optional exact deployment reference.</summary>
    public string? Deployment { get; init; }
    /// <summary>Optional immutable image digest.</summary>
    public string? Image { get; init; }
    /// <summary>Optional credential-free target endpoint for the run plan.</summary>
    public string? Endpoint { get; init; }
}

/// <summary>Detached declared planning artifacts. This object alone proves neither evidence eligibility nor approval to execute.</summary>
public sealed class CheckpointPlanArtifact
{
    private readonly byte[] _checkpoint;
    private readonly byte[] _plan;
    internal CheckpointPlanArtifact(byte[] checkpoint, byte[] plan, string templateDigest, string? catalogueDigest)
    {
        _checkpoint = checkpoint; _plan = plan; TemplateDigest = templateDigest; CatalogueDigest = catalogueDigest;
        CheckpointDigest = Hash(checkpoint); PlanDigest = Hash(plan);
        Fingerprint = Hash(AefJsonWriter.Compact(new JsonObject
        {
            ["checkpointDigest"] = CheckpointDigest, ["planDigest"] = PlanDigest,
            ["templateDigest"] = TemplateDigest, ["catalogueDigest"] = CatalogueDigest
        }));
    }
    /// <summary>SHA-256 of the exact checkpoint bytes.</summary>
    public string CheckpointDigest { get; }
    /// <summary>SHA-256 of the exact run-plan bytes.</summary>
    public string PlanDigest { get; }
    /// <summary>Exact input-template digest.</summary>
    public string TemplateDigest { get; }
    /// <summary>Exact external catalogue digest, or absent when none was supplied.</summary>
    public string? CatalogueDigest { get; }
    /// <summary>Digest binding both artifacts and their declared policy inputs.</summary>
    public string Fingerprint { get; }
    /// <summary>A detached checkpoint document.</summary>
    public JsonObject Checkpoint() => AefJsonReader.ParseDocument(_checkpoint);
    /// <summary>A detached run-plan document.</summary>
    public JsonObject Plan() => AefJsonReader.ParseDocument(_plan);
    /// <summary>A detached copy of the exact checkpoint bytes.</summary>
    public byte[] CheckpointBytes() => (byte[])_checkpoint.Clone();
    /// <summary>A detached copy of the exact run-plan bytes.</summary>
    public byte[] PlanBytes() => (byte[])_plan.Clone();
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

/// <summary>Pure production of canonical planned artifacts. Evidence adoption, storage, target analysis and approval are separate guarded services.</summary>
public static class CheckpointPlanBuilder
{
    /// <summary>Builds exact planned documents without I/O, provider calls or implicit rule/version resolution.</summary>
    public static CheckpointPlanArtifact Build(CheckpointTemplate template, CheckpointPlanningSubject subject,
        string checkpointId, string planId, RequirementCatalogue? catalogue = null)
    {
        ArgumentNullException.ThrowIfNull(template); ArgumentNullException.ThrowIfNull(subject);
        var source = template.ToJson(); var lanes = source["lanes"]!.DeepClone().AsArray();
        var requirements = catalogue?.Requirements.ToDictionary(x => x.Id, StringComparer.Ordinal);
        foreach (var lane in lanes.Cast<JsonObject>())
        {
            var ids = AefNode.Strings(lane["requirements"]).ToArray();
            if (ids.Length == 0) continue;
            if (requirements is null || ids.Any(id => !requirements.ContainsKey(id)))
                throw CheckpointTemplateReader.Bad("a lane names an unconfigured or unknown requirement");
            var seconds = ids.Min(id => requirements[id].FreshnessSeconds);
            if (AefNode.String(lane["freshness"]) is { } declared && AefDuration.Seconds(declared) != seconds)
                throw CheckpointTemplateReader.Bad("lane freshness differs from the shortest mapped requirement freshness");
            lane["freshness"] = Duration(seconds);
        }
        var checkpointSubject = Subject(subject, checkpoint: true);
        var checkpoint = new JsonObject
        {
            ["schemaVersion"] = "1.0", ["checkpointId"] = checkpointId,
            ["template"] = new JsonObject { ["ref"] = template.Ref, ["version"] = template.Version },
            ["subject"] = checkpointSubject, ["lanes"] = lanes, ["state"] = "planned", ["outcome"] = null,
            ["ext"] = Provenance(template, catalogue, source)
        };
        var plan = new JsonObject
        {
            ["schemaVersion"] = "1.0", ["planId"] = planId, ["checkpointId"] = checkpointId,
            ["subject"] = Subject(subject, checkpoint: false), ["suites"] = source["suites"]!.DeepClone(),
            ["limits"] = source["limits"]!.DeepClone(), ["ext"] = Provenance(template, catalogue, source)
        };
        foreach (var field in source["execution"]!.AsObject()) plan.Add(field.Key, field.Value?.DeepClone());
        CheckpointTemplateReader.Validate("checkpoint", checkpoint); CheckpointTemplateReader.Validate("run-plan", plan);
        return new(AefJsonWriter.Document(checkpoint, CheckpointTemplateReader.MaxBytes),
            AefJsonWriter.Document(plan, CheckpointTemplateReader.MaxBytes), template.Digest, catalogue?.Digest);
    }

    private static JsonObject Subject(CheckpointPlanningSubject subject, bool checkpoint)
    {
        var result = new JsonObject { ["ref"] = subject.Ref, ["version"] = subject.Version };
        if (subject.Image is not null) result["image"] = subject.Image;
        if (subject.Deployment is not null) result["deployment"] = subject.Deployment;
        if (!checkpoint && subject.Endpoint is not null) result["endpoint"] = subject.Endpoint;
        if (subject.ResolvedFrom is not null)
        {
            if (string.IsNullOrWhiteSpace(subject.ResolvedFrom) || subject.ResolvedFrom.Length > 256 || subject.ResolvedAt is not { IsValid: true } at)
                throw CheckpointTemplateReader.Bad("a requested alias/version needs an explicit valid resolution time");
            if (checkpoint) { result["resolvedFrom"] = subject.ResolvedFrom; result["resolvedAt"] = at.ToString(); }
        }
        else if (subject.ResolvedAt is not null) throw CheckpointTemplateReader.Bad("a resolution time needs its original requested version");
        return result;
    }

    private static JsonObject Provenance(CheckpointTemplate template, RequirementCatalogue? catalogue, JsonObject source) => new()
    {
        ["agenteval"] = new JsonObject
        {
            ["planning"] = new JsonObject
            {
                ["schemaVersion"] = "1.0", ["templateDigest"] = template.Digest,
                ["catalogueDigest"] = catalogue?.Digest, ["ruleSources"] = source["ruleSources"]!.DeepClone(),
                ["comparisonOnlyLanes"] = source["comparisonOnlyLanes"]?.DeepClone()
            }
        }
    };

    private static string Duration(long seconds)
    {
        // Requirement catalogue 1.0 bounds seconds to 100 years; normalized day counts fit ENC-9's five digits.
        var days = seconds / 86400; var rest = seconds % 86400; var hours = rest / 3600; rest %= 3600;
        var minutes = rest / 60; var remainder = rest % 60;
        if (seconds < 0 || days > 99999) throw CheckpointTemplateReader.Bad("requirement freshness is outside the portable duration range");
        static string Part(long value, string suffix) => value == 0 ? "" : value.ToString(CultureInfo.InvariantCulture) + suffix;
        var date = Part(days, "D"); var time = Part(hours, "H") + Part(minutes, "M") + Part(remainder, "S");
        return "P" + date + (time.Length == 0 ? date.Length == 0 ? "T0S" : "" : "T" + time);
    }
}

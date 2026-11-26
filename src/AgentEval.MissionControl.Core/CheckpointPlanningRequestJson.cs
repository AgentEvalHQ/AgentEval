// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Json;

namespace AgentEval.MissionControl.Core;

/// <summary>Closed, bounded command configuration shared by native command copying and the actual public CLI.</summary>
public static class CheckpointPlanningRequestJson
{
    /// <summary>Restores exact persisted command inputs, including refused/baseline selections and old index bindings. This does not create a current preview.</summary>
    public static CheckpointPlanningRequest ReadSaved(CheckpointPlanningBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle); var report = bundle.Report();
        return Read(AefJsonWriter.Document(new JsonObject
        {
            ["schemaVersion"] = "1.0", ["templateId"] = report["templateId"]?.DeepClone(),
            ["subjectRef"] = report["requestedSubjectRef"]?.DeepClone(), ["requestedVersion"] = report["requestedVersion"]?.DeepClone(),
            ["checkpointId"] = bundle.CheckpointId, ["planId"] = report["requestedPlanId"]?.DeepClone(),
            ["at"] = report["evaluatedAt"]?.DeepClone(), ["evidence"] = report["selections"]?.DeepClone()
        }, 1 << 20));
    }
    /// <summary>Encodes explicit intent, with exact UTC time and source/index/hash bindings. This is not an approval capability.</summary>
    public static byte[] Write(CheckpointPlanningRequest request) => AefJsonWriter.Document(new JsonObject
    {
        ["schemaVersion"] = "1.0", ["templateId"] = request.TemplateId, ["subjectRef"] = request.SubjectRef,
        ["requestedVersion"] = request.RequestedVersion, ["checkpointId"] = request.CheckpointId, ["planId"] = request.PlanId,
        ["at"] = request.At.ToString(), ["evidence"] = new JsonArray(request.Evidence.Select(s => (JsonNode?)new JsonObject
        {
            ["sourceId"] = s.SourceId, ["lane"] = s.Lane, ["indexInstanceId"] = s.Binding.IndexInstanceId,
            ["indexGeneration"] = s.Binding.IndexGeneration, ["runHash"] = s.Binding.RunHash
        }).ToArray())
    }, 1 << 20);

    /// <summary>Reads strict UTF-8/I-JSON, at most 1 MiB and eight explicit selections; unknown fields refuse.</summary>
    public static CheckpointPlanningRequest Read(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > 1 << 20) throw Bad("request exceeds 1 MiB");
        var root = AefJsonReader.ParseDocument(bytes.Span);
        Members(root, "schemaVersion", "templateId", "subjectRef", "requestedVersion", "checkpointId", "planId", "at", "evidence");
        if (Text(root, "schemaVersion") != "1.0" || root["evidence"] is not JsonArray { Count: <= 8 } evidence) throw Bad("unsupported schema or evidence count");
        var selections = evidence.Select(node =>
        {
            if (node is not JsonObject entry) throw Bad("evidence[] must be an object");
            Members(entry, "sourceId", "lane", "indexInstanceId", "indexGeneration", "runHash");
            if (entry["indexGeneration"] is not JsonValue value || !value.TryGetValue<long>(out var generation) || generation < 0) throw Bad("invalid indexGeneration");
            return new PlanningEvidenceSelection(Text(entry, "sourceId"), entry["lane"] is null ? null : Text(entry, "lane"),
                new(Text(entry, "indexInstanceId"), generation, Text(entry, "runHash")));
        }).ToArray();
        return new(Text(root, "templateId"), Text(root, "subjectRef"), Text(root, "requestedVersion"), Text(root, "checkpointId"),
            Text(root, "planId"), AefTime.Parse(Text(root, "at")), Array.AsReadOnly(selections));
    }
    private static void Members(JsonObject root, params string[] allowed)
    { if (root.Any(p => !allowed.Contains(p.Key, StringComparer.Ordinal))) throw Bad("unknown request member"); }
    private static string Text(JsonObject node, string key)
    {
        if (node[key] is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text) ||
            text.Length > 4096 || text.Any(char.IsControl)) throw Bad("missing or invalid " + key);
        return text;
    }
    private static FormatException Bad(string actual) => new("Expected: a bounded exact checkpoint planning request. Actual: " + actual +
        ". Suggestions: copy a fresh complete request from the current planning preview. Because: omitted source and authority fields cannot be inferred.");
}

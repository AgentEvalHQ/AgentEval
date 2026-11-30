// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Results;
using AgentEval.Results.Ingestion;
using AgentEval.Results.Integrity;
using AgentEval.Results.Requirements;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;

namespace AgentEval.Indexing;

/// <summary>Reads recorded gate/result/trial/evidence relationships from an owned seal-verified snapshot.</summary>
public interface IAefLineageReader
{
    /// <summary>Requires the expected run hash and explicit view time. Never fetches content or modifies evidence.</summary>
    VerifiedAefLineage Read(string directory, string expectedRunHash, AefTime at, AefLineageLimits limits,
        TrustPolicy? policy = null, CancellationToken cancellationToken = default);
}
/// <summary>Lineage, result detail and its oversized trace from one verified capture.</summary>
public sealed record VerifiedAefTraceTrial(VerifiedAefLineage Graph, VerifiedResultDetail Detail, AefTraceViewportSnapshot Trace);

/// <summary>Prepares the exact linked trial and its projection from a single owned AEF capture.</summary>
public interface IAefTraceTrialReader
{
    /// <summary>Returns null when the result does not have a supported oversized trace.</summary>
    VerifiedAefTraceTrial? ReadTraceTrial(string directory, string expectedRunHash, string resultId, AefTime at,
        AefLineageLimits limits, TrustPolicy? policy = null, CancellationToken cancellationToken = default);
}

/// <summary>Shares AEF capture, protocol verification, overlay and effective-view implementations; no second protocol parser.</summary>
public sealed partial class AefLineageReader : IAefLineageReader, IAefTraceTrialReader
{
    private static readonly AefTraceLimits WholeTraceLimits = new();

    /// <inheritdoc />
    public VerifiedAefLineage Read(string directory, string expectedRunHash, AefTime at, AefLineageLimits limits,
        TrustPolicy? policy = null, CancellationToken cancellationToken = default) =>
        ReadCore(directory, expectedRunHash, at, limits, policy, cancellationToken, null).Graph;

    /// <inheritdoc />
    public VerifiedAefTraceTrial? ReadTraceTrial(string directory, string expectedRunHash, string resultId, AefTime at,
        AefLineageLimits limits, TrustPolicy? policy = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(resultId) || resultId.Length > 1024 || resultId.Trim() != resultId ||
            resultId.Any(char.IsControl))
            throw new EvidenceIndexException("invalid-trace-viewport");
        return ReadCore(directory, expectedRunHash, at, limits, policy, cancellationToken, resultId).Trial;
    }

    private static (VerifiedAefLineage Graph, VerifiedAefTraceTrial? Trial) ReadCore(string directory,
        string expectedRunHash, AefTime at, AefLineageLimits limits, TrustPolicy? policy,
        CancellationToken cancellationToken, string? trialId)
    {
        ArgumentNullException.ThrowIfNull(limits); limits.Validate(); cancellationToken.ThrowIfCancellationRequested();
        if (!at.IsValid || expectedRunHash is not { Length: 64 } || expectedRunHash.Any(c => !char.IsAsciiHexDigitLower(c)))
            throw new EvidenceIndexException("invalid-lineage-request");
        try
        {
            using var snapshot = AefReadSnapshot.Capture(directory, new AefStagingOptions
            { MaxBytes = limits.MaxCaptureBytes, MaxFileBytes = limits.MaxCaptureBytes }, cancellationToken);
            var folder = AefRunFolder.Open(snapshot.FullName); var documents = AefRunDocuments.Read(folder);
            if (!documents.AllRead) throw Bad();
            var results = documents.Results.Objects.Select(p => p.Value).ToArray();
            var gates = documents.Gates.Objects.Select(p => p.Value).ToArray();
            var evidence = documents.Evidence.Objects.Select(p => p.Value).ToArray();
            if ((long)results.Length + gates.Length + evidence.Length > limits.MaxNodes) throw Limit();
            // Check the bounded structural graph before asking any downstream reader to walk it.
            var edges = Edges(results, gates, evidence, limits, cancellationToken);
            var verified = AefRunVerifier.Verify(folder, new AefVerifyOptions { Policy = policy }, out _, documents);
            if (verified.Outcome != AefOutcome.Intact || verified.RunHash?.Value != expectedRunHash) throw Bad();
            var chain = OverlayChain.Verify(folder, documents);
            if (chain.Problems.Any(p => p.Path != "overlays/events.ndjson" || p.Code != "uncovered"))
                throw new EvidenceIndexException("invalid-overlay");
            if ((long)results.Length + gates.Length + evidence.Length + chain.Events.Count > limits.MaxNodes) throw Limit();
            var view = EffectiveView.ComputeHistorical(folder, documents, chain, at, policy);
            var overrides = view.Results.ToDictionary(r => r.ResultId, StringComparer.Ordinal);
            var nodes = new List<AefLineageResult>();
            foreach (var result in results)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = Id(result, "resultId"); var state = Id(result, "state"); overrides.TryGetValue(id, out var changed);
                var trials = result["trials"] as JsonObject;
                nodes.Add(new(id, AefNode.String(result["parentResultId"]), AefNode.String(result["caseId"]), Id(result, "path"), Count(result["trial"]),
                    trials is null ? null : new(Count(trials["n"])!.Value, Count(trials["passed"])!.Value, Id(trials, "aggregation"), trials["agree"]!.GetValue<bool>()),
                    state, changed?.EffectiveState ?? state, changed?.Event, AefNode.String(result["severity"]),
                    Json(result["evaluator"])!.Value, Json(result["scores"]), Json(result["aggregation"]), Json(result["component"]), Json(result["verdictRule"]),
                    Json(result["annotator"]), Json(result["reasoning"]), Json(result["traceLink"]), Json(AefNode.At(result,"ext","agenteval.comparison","facts")),
                    Strings(result["evidence"])));
            }
            var decisions = Decisions(chain, view, at, cancellationToken);
            var declarations = evidence.Select(e => new AefLineageEvidence(Id(e,"evidenceId"), Id(e,"kind"), AefNode.String(e["digest"]),
                Json(e["link"])!.Value, AefNode.String(e["link"]?["blob"]) is { } blob && blob.StartsWith("sha256:",StringComparison.Ordinal)
                    && view.Withheld.Contains(blob[7..],StringComparer.Ordinal) ? "withheld" : "reference-only; not fetched")).ToArray();
            var gateNodes = gates.Select(g => new AefLineageGate(Id(g,"decisionId"),Id(g,"gateId"),Id(g,"outcome"),
                (int)Count(g["exitCode"])!.Value,Id(g,"decidedAt"),Json(g["rule"])!.Value,Json(g["inputs"])!.Value,
                AefNode.String(g["comparability"]),Strings(g["decisive"]))).ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            var graph = new VerifiedAefLineage(documents.RunId!, expectedRunHash, AefRunFinalizer.SnapshotDigest(folder,cancellationToken),
                RequirementEvidenceReader.PolicyDigest(policy),at.ToString(),documents.Status!,"intact",verified.SignedBy,snapshot.Bytes,
                Json(documents.Run?["suite"]?["executionPolicy"]),gateNodes.Select(g=>new AefLineageReference("gate",g.DecisionId)).ToArray(),
                nodes.Where(n=>n.ParentResultId is null && n.Trial is null).Select(n=>new AefLineageReference("result",n.ResultId)).ToArray(),
                AefNode.Objects(documents.Metrics?["metrics"]).Select(m=>new AefLineageMetric(Id(m,"id"),Id(m,"kind"),Id(m,"direction"),
                    AefNode.Number(AefNode.At(m,"scale","min")),AefNode.Number(AefNode.At(m,"scale","max")),AefNode.String(m["unit"]))).ToArray(),
                nodes,gateNodes,declarations,edges,decisions,view.UnsealedEvents,documents.Traces.Present?"recorded; decode not performed by this query":"not-recorded");
            if (trialId is null || !documents.Traces.Present || folder.Size("traces.otlp.jsonl") <= WholeTraceLimits.MaxTraceBytes ||
                !nodes.Any(node => node.ResultId == trialId && node.TraceLink is not null))
                return (graph, null);

            var trace = AefTraceViewportReader.ProjectSelection(folder, documents, null, trialId, expectedRunHash,
                graph.SnapshotDigest, graph.PolicyDigest, cancellationToken);
            if (trace.Trace.SpanCount <= WholeTraceLimits.MaxSpans) return (graph, null);
            var detail = AefResultDetailReader.Project(folder, documents, chain, expectedRunHash, trialId, at,
                policy, cancellationToken, (view, graph.SnapshotDigest, graph.PolicyDigest));
            return (graph, detail is null ? null : new(graph, detail, trace));
        }
        catch (AefStagingException error) { throw new EvidenceIndexException(error.Code == "limit" ? "lineage-limit" : "evidence-unavailable"); }
        catch (JsonException) { throw new EvidenceIndexException("lineage-limit"); }
    }
    private static string Id(JsonObject value,string property) => AefNode.String(value[property]) is { Length: >0 } id ? id : throw Bad();
    private static long? Count(JsonNode? value)
    {
        if(value is null)return null;var number=AefNode.Number(value);
        if(number is null||!double.IsFinite(number.Value)||number<0||number>9007199254740991L||Math.Truncate(number.Value)!=number)throw Bad();
        return(long)number.Value;
    }
    private static JsonElement? Json(JsonNode? node) => node is null ? null : JsonSerializer.SerializeToElement(node);
    private static IReadOnlyList<string> Strings(JsonNode? node) => node is null ? [] : AefNode.Strings(node).ToArray();
    private static EvidenceIndexException Bad() => new("invalid-lineage-evidence");
    private static EvidenceIndexException Limit() => new("lineage-limit");
}

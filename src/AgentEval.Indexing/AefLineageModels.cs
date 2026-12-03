// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json;
using AgentEval.Results.Integrity;

namespace AgentEval.Indexing;

/// <summary>Host-owned finite graph budgets. Refusal never returns a silently truncated graph.</summary>
public sealed class AefLineageLimits
{
    /// <summary>Ordinary captured source bytes, 1..64 MiB.</summary>
    public long MaxCaptureBytes { get; init; } = 64L << 20;
    /// <summary>Results, gates, evidence declarations and overlay rows together, 1..10000.</summary>
    public int MaxNodes { get; init; } = 10_000;
    /// <summary>Recorded structural/reference edges, 1..40000.</summary>
    public int MaxEdges { get; init; } = 40_000;
    /// <summary>Maximum structural graph depth, 1..256.</summary>
    public int MaxDepth { get; init; } = 256;
    /// <summary>Rendered detached report bytes, 1..2 MiB, enforced by the query host.</summary>
    public int MaxResponseBytes { get; init; } = 2 << 20;
    /// <summary>Refuses a host configuration that removes or exceeds the shared ceilings.</summary>
    public void Validate()
    {
        if (MaxCaptureBytes is < 1 or > (64L << 20) || MaxNodes is < 1 or > 10_000 || MaxEdges is < 1 or > 40_000 ||
            MaxDepth is < 1 or > 256 || MaxResponseBytes is < 1 or > (2 << 20))
            throw new ArgumentOutOfRangeException(nameof(AefLineageLimits), "Expected: finite lineage limits within shared ceilings. Actual: invalid limits. Suggestions: tighten the documented budgets. Because: hosts cannot remove graph bounds.");
    }
}
/// <summary>A run-scoped entity reference. Kind distinguishes result, gate decision and evidence identifiers.</summary>
public sealed record AefLineageReference(string Kind, string Id);
/// <summary>A recorded relationship, not an inferred causal verdict. Decisive edges come only from producer declarations.</summary>
public sealed record AefLineageEdge(AefLineageReference From, AefLineageReference To, string Kind);
/// <summary>Recorded per-path rollup facts. Null never becomes a one-trial population.</summary>
public sealed record AefLineageTrials(long N, long Passed, string Aggregation, bool Agree);
/// <summary>Declared metric meaning, not inferred from observed values or a display label.</summary>
public sealed record AefLineageMetric(string Id,string Kind,string Direction,double? Minimum,double? Maximum,string? Unit);
/// <summary>A selected result with exact case/path/trial identity and recorded lens metadata; no captured text is embedded.</summary>
public sealed record AefLineageResult(string ResultId, string? ParentResultId, string? CaseId, string Path, long? Trial,
    AefLineageTrials? Trials, string SealedState, string EffectiveState, string? OverrideEvent, string? Severity,
    JsonElement Evaluator, JsonElement? Scores, JsonElement? Aggregation, JsonElement? Component, JsonElement? VerdictRule,
    JsonElement? Annotator, JsonElement? Reasoning, JsonElement? TraceLink, JsonElement? ComparisonFacts,
    IReadOnlyList<string> EvidenceIds);
/// <summary>A gate decision as recorded, with its input/decisive references preserved separately from result rules.</summary>
public sealed record AefLineageGate(string DecisionId, string GateId, string Outcome, int ExitCode, string DecidedAt,
    JsonElement Rule, JsonElement Inputs, string? Comparability, IReadOnlyList<string> Decisive);
/// <summary>A cited declaration, not fetched content. Withheld references never imply readable text.</summary>
public sealed record AefLineageEvidence(string EvidenceId, string Kind, string? Digest, JsonElement Link, string Availability);
/// <summary>An attributed overlay declaration in file order; verification, view-time inclusion and authority are explicit.</summary>
public sealed record AefLineageDecision(int Line, string EventId, string Kind, JsonElement Target, string At, string? Expires,
    string Identity, string? Assurance, string? State, string? Reason, bool Verified, bool IncludedAtViewTime, bool? Current, bool? WaiverActive);
/// <summary>Detached graph from one owned verified snapshot. Recorded decisions are never recomputed from overlay-effective values.</summary>
public sealed record VerifiedAefLineage(string RunId, string RunHash, string SnapshotDigest, string PolicyDigest, string At,
    string RunStatus, string Integrity, IReadOnlyList<string>? SignedBy, long CapturedBytes, JsonElement? ExecutionPolicy,
    IReadOnlyList<AefLineageReference> GateRoots, IReadOnlyList<AefLineageReference> ResultRoots, IReadOnlyList<AefLineageMetric> Metrics,
    IReadOnlyList<AefLineageResult> Results, IReadOnlyList<AefLineageGate> Gates, IReadOnlyList<AefLineageEvidence> Evidence,
    IReadOnlyList<AefLineageEdge> Edges, IReadOnlyList<AefLineageDecision> Decisions, int UnsealedEvents, string TraceAvailability)
{
    /// <summary>State/review effects use declared historical time; full declarations and current privacy remain visible.</summary>
    public string OverlayView => EffectiveView.HistoricalProjection;
    /// <summary>Gate decisions lead when recorded; ungated result roots remain available rather than being dropped.</summary>
    public string RootMode => GateRoots.Count > 0 ? "recorded-gates" : "recorded-result-roots; no gate recorded";
    /// <summary>Sealed producer-declared causality; effective overrides stay a separate display channel.</summary>
    public string VerdictPathBasis => "sealed-producer-declarations";
    /// <summary>Trust is distinct from integrity; null means no signer policy was supplied.</summary>
    public string SignatureTrust => SignedBy is null ? "not_checked" : SignedBy.Count == 0 ? "no-trusted-signer" : "verified-signer";
}

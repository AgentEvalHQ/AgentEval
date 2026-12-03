// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json;
using AgentEval.Results.Observations;

namespace AgentEval.Indexing;

/// <summary>Host-owned finite recording budgets. Exceeding a limit refuses the entire recording, never a truncated success.</summary>
public sealed class AefTraceLimits
{
    /// <summary>All captured source files together, 1..64 MiB.</summary>
    public long MaxCaptureBytes { get; init; } = 64L << 20;
    /// <summary>Original and re-encoded trace payload bytes, each 1..8 MiB.</summary>
    public int MaxTraceBytes { get; init; } = 8 << 20;
    /// <summary>OTLP messages across the recording, 1..1024.</summary>
    public int MaxMessages { get; init; } = 1024;
    /// <summary>Span occurrences across all messages, 1..10000.</summary>
    public int MaxSpans { get; init; } = 4096;
    /// <summary>Recorded parent and span-link edges together, 1..40000.</summary>
    public int MaxEdges { get; init; } = 40_000;
    /// <summary>Local parent hierarchy depth, 1..256; link edges are not parentage.</summary>
    public int MaxDepth { get; init; } = 256;
    /// <summary>Aggregate JSON values across all messages, 1..1000000.</summary>
    public int MaxItems { get; init; } = 100_000;
    /// <summary>Result/evidence declarations inspected for exact span links, 1..10000.</summary>
    public int MaxDeclarations { get; init; } = 10_000;
    /// <summary>Actual detached query response bytes, 1..2 MiB, enforced by the query host.</summary>
    public int MaxResponseBytes { get; init; } = 2 << 20;
    /// <summary>Refuses removal of the shared ceilings.</summary>
    public void Validate()
    {
        if(MaxCaptureBytes is <1 or >(64L<<20)||MaxTraceBytes is <1 or >(8<<20)||MaxMessages is <1 or >1024||
            MaxSpans is <1 or >10000||MaxEdges is <1 or >40000||MaxDepth is <1 or >256||MaxItems is <1 or >1000000||
            MaxDeclarations is <1 or >10000||MaxResponseBytes is <1 or >(2<<20))
            throw new ArgumentOutOfRangeException(nameof(AefTraceLimits),"Expected: finite sealed-trace limits within shared ceilings. Actual: invalid limits. Suggestions: tighten the documented budgets. Because: recording reads must stay bounded.");
    }
}
/// <summary>Exact run-local span identity; a span ID alone is insufficient.</summary>
public sealed record AefTraceSpanReference(string TraceId,string SpanId);
/// <summary>A recorded edge; external references remain explicitly unresolved rather than becoming synthetic spans.</summary>
public sealed record AefTraceEdge(AefTraceSpanReference From,AefTraceSpanReference To,string Kind,string Availability);
/// <summary>One recorded resource, shared across all of its instrumentation scopes rather than amplified per scope/span.</summary>
public sealed record AefTraceResource(int Id,int MessageLine,int ResourceIndex,string SchemaUrl,JsonElement? Resource);
/// <summary>One recorded instrumentation scope, referencing its shared resource. Raw metadata is never fetched externally.</summary>
public sealed record AefTraceContext(int Id,int ResourceId,int ScopeIndex,string ScopeSchemaUrl,JsonElement? Scope);
/// <summary>One recognized source of a normalized value; decimal integer text preserves all signed 64-bit precision in JSON clients.</summary>
public sealed record AefTraceFieldSource(string Location,string Attribute,string Profile,string? Issue,string? TextValue,string? IntegerValue);
/// <summary>Existing OTLP mapping semantics, preserving missing/invalid/conflict instead of selecting an arbitrary alias.</summary>
public sealed record AefTraceField(string Name,OtlpFieldState State,string? TextValue,string? IntegerValue,IReadOnlyList<AefTraceFieldSource> Sources);
/// <summary>Recorded event timing/name; original attributes and producer loss counters remain in the raw span.</summary>
public sealed record AefTraceEvent(string? TimeNanos,string Name,int AttributeCount);
/// <summary>A decoded recorded span. Decimal nanosecond strings are exact; absent timing and invalid ranges remain explicit.</summary>
public sealed record AefTraceSpan(int Ordinal,int ContextId,int SpanIndex,AefTraceSpanReference Reference,string ParentSpanId,
    string ParentAvailability,string Name,int Kind,string? StartNanos,string? EndNanos,string? DurationNanos,string Timing,
    int? StatusCode,string? StatusMessage,string MappingRevision,IReadOnlyList<string> Profiles,int UnmappedAttributeCount,
    IReadOnlyList<AefTraceField> Fields,IReadOnlyList<AefTraceEvent> Events,JsonElement RawSpan)
{
    /// <summary>Absent recognized fields stay missing; no cost, token count or model is inferred from other fields or names.</summary>
    public AefTraceField Field(string name)=>Fields.SingleOrDefault(f=>f.Name==name)??new(name,OtlpFieldState.Missing,null,null,[]);
}
/// <summary>A producer-recorded result/evidence reference with normalized lower-case lookup IDs and explicit local/external availability.</summary>
public sealed record AefRecordedTraceLink(string Kind,string Id,string TraceId,string? SpanId,string Availability);
/// <summary>Detached bounded recording from one owned verified AEF snapshot. Telemetry status is never an evaluation verdict.</summary>
public sealed record VerifiedAefTrace(string RunId,string RunHash,string SnapshotDigest,string PolicyDigest,string At,
    string RunStatus,string Integrity,IReadOnlyList<string>? SignedBy,int WithheldBlobs,long CapturedBytes,string ContentCapture,string TargetMode,
    string Availability,int MessageCount,IReadOnlyList<AefTraceResource> Resources,IReadOnlyList<AefTraceContext> Contexts,IReadOnlyList<AefTraceSpan> Spans,
    IReadOnlyList<AefTraceSpanReference> Roots,IReadOnlyList<AefTraceEdge> Edges,IReadOnlyList<AefRecordedTraceLink> RecordedLinks,
    string? SelectedResultId,string SelectionAvailability,AefRecordedTraceLink? SelectedLink,int UnsealedEvents)
{
    /// <summary>Signature authority is distinct from source integrity.</summary>
    public string SignatureTrust=>SignedBy is null?"not_checked":SignedBy.Count==0?"no-trusted-signer":"verified-signer";
    /// <summary>This is a recorded execution, never live playback or a rerun.</summary>
    public string Basis=>"sealed-recording";
}

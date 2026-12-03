// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Text.Json;
using AgentEval.Models;
using AgentEval.Results.ToolSequences;
using AgentEval.Results.Writing;

namespace AgentEval.Results.Adapters.Native;

/// <summary>Captures an explicitly applied expected sequence and the independent tool-usage recorder; it does not enforce TestCase.ExpectedTools hints.</summary>
public static class AefNativeToolSequence
{
    /// <summary>Snapshots exact occurrences, JSON values and producer call/span references. Null recorder remains unknown, not zero calls.</summary>
    /// <param name="expected">Explicit ordered expectation used by the producer's check.</param>
    /// <param name="observed">Observed tool report, or null when no recorder supplied one.</param>
    /// <param name="match">exact-order or ordered-subsequence.</param>
    /// <param name="spans">Optional exact call-ID-to-recorded-span links; no matching by name or adjacency.</param>
    public static AefToolSequenceDocument Capture(IReadOnlyList<string> expected, ToolUsageReport? observed,
        string match = "exact-order", IReadOnlyDictionary<string, AefTraceLink>? spans = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Count > AefToolSequenceCodec.MaxCalls || observed?.Count > AefToolSequenceCodec.MaxCalls)
            throw new AefInputException("Expected: at most 256 expected and observed occurrences. Actual: larger sequence. Suggestions: use a bounded workload or retain separate evidence. Because: the alignment profile never truncates calls.");
        var document = new AefToolSequenceDocument(match, expected.ToArray(), observed?.Calls.OrderBy(c => c.Order).Select(c => new AefToolSequenceCall(
            c.CallId, c.Name, c.Order, c.WasExecuted, c.HasError,
            c.Arguments is null ? null : JsonSerializer.Serialize(c.Arguments),
            c.Result is not null || c.WasExecuted ? JsonSerializer.Serialize(c.Result) : null,
            c.ApprovalState, c.ExecutorId, spans?.GetValueOrDefault(c.CallId))).ToArray(), "AgentEval.ToolUsageReport", observed?.DroppedApprovalRequestCount ?? 0);
        // Snapshot/validate now, before a running writer mutates any evidence files.
        return AefToolSequenceCodec.Read(AefToolSequenceCodec.Write(document));
    }
}

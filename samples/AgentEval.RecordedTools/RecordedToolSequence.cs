// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using AgentEval.Models;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Observations;
using AgentEval.Results.ToolSequences;
using AgentEval.Results.Writing;

namespace AgentEval.RecordedTools;

// Sample-local producer mapping. Only an explicit, unique recorded call ID supplies a span link.
internal static class RecordedToolSequence
{
    internal static AefToolSequenceDocument Capture(IReadOnlyList<string> expected, ToolUsageReport? report, OtlpTraceBatch recording)
    {
        var links = recording.Resources.SelectMany(r => r.Scopes).SelectMany(s => s.Spans)
            .Select(s => new { Span = s, Id = s.Attributes.SingleOrDefault(a => a.Key == "gen_ai.tool.call.id")?.Value as OtlpValue.Text })
            .Where(s => s.Id is { Value.Length: > 0 })
            .GroupBy(s => s.Id!.Value, StringComparer.Ordinal).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => new AefTraceLink(g.Single().Span.TraceId, g.Single().Span.SpanId), StringComparer.Ordinal);
        return AefNativeToolSequence.Capture(expected, report, spans: links);
    }
}

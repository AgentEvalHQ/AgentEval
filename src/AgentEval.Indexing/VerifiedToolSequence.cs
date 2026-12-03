// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Results.ToolSequences;
using AgentEval.Results.Json;
using AgentEval.Results.Runs;

namespace AgentEval.Indexing;

/// <summary>One descriptive occurrence alignment. Missing/extra describes name/order, never a recomputed evaluation verdict.</summary>
/// <param name="Kind">matched, missing or extra.</param>
/// <param name="ExpectedIndex">Zero-based declared occurrence, absent for an extra observed call.</param>
/// <param name="ObservedIndex">Zero-based call in recorded chronological order, absent for a missing expected occurrence.</param>
public sealed record ToolSequenceAlignmentRow(string Kind, int? ExpectedIndex, int? ObservedIndex);

/// <summary>Descriptive name alignment counts, available only for a complete recorded sequence.</summary>
public sealed record ToolSequenceAlignmentCounts(int Matched, int Missing, int Extra);

/// <summary>Exact result-cited, privacy-bound tool-sequence read model. An unavailable/unsupported document never yields guessed rows.</summary>
/// <param name="Availability">available, not-recorded, incomplete, or the exact content/format refusal status.</param>
/// <param name="EvidenceId">Exact cited evidence identifier.</param>
/// <param name="Digest">Verified blob digest, when declared.</param>
/// <param name="Document">Validated producer declaration, absent when unavailable.</param>
/// <param name="Rows">Bounded ordinal longest-common-subsequence alignment; empty when observation capture is unknown or incomplete.</param>
/// <param name="Counts">Descriptive counts, absent when alignment cannot be established.</param>
public sealed record VerifiedToolSequence(string Availability, string? EvidenceId, string? Digest, AefToolSequenceDocument? Document,
    IReadOnlyList<ToolSequenceAlignmentRow> Rows, ToolSequenceAlignmentCounts? Counts);

internal static class ToolSequenceProjection
{
    internal static VerifiedToolSequence? Read(JsonObject result, IReadOnlyList<VerifiedEvidenceContent> content, CancellationToken ct)
    {
        if (result["ext"] is not JsonObject ext || !ext.TryGetPropertyValue(AefToolSequenceCodec.Extension, out var marker)) return null;
        string? id = null; string? digest = null;
        VerifiedToolSequence Unavailable(string status) => new(status, id, digest, null, [], null);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (marker is not JsonObject declaration) return Unavailable("invalid");
            if (AefNode.Number(declaration["version"]) is not { } v || v != Math.Truncate(v)) return Unavailable("invalid");
            if (v != 1) return Unavailable("unsupported-version");
            id = declaration["evidenceId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id) || id.Length > 1024 || id.Any(char.IsControl)) return Unavailable("invalid");
            if (result["evidence"] is not JsonArray cited || !cited.Any(x => x?.GetValue<string>() == id)) return Unavailable("not-cited");
            var item = content.SingleOrDefault(x => x.EvidenceId == id);
            if (item is null) return Unavailable("preview-omitted");
            digest = item.Digest;
            if (item.Kind != "document") return Unavailable("invalid-kind");
            if (item.Status != "available") return Unavailable(item.Status);
            if (item.Text is null) return Unavailable("invalid");
            AefToolSequenceDocument document;
            try { document = AefToolSequenceCodec.Read(Encoding.UTF8.GetBytes(item.Text)); }
            catch (NotSupportedException) { return Unavailable("unsupported-version"); }
            catch (Exception error) when (error is AefReadException or ArgumentException or FormatException or InvalidOperationException) { return Unavailable("invalid"); }
            ct.ThrowIfCancellationRequested();
            if (document.Observed is null) return new("not-recorded", id, digest, document, [], null);
            if (document.OmittedObservedCalls > 0) return new("incomplete", id, digest, document, [], null);
            var rows = Align(document.Expected, document.Observed, ct);
            return new("available", id, digest, document, rows, new(rows.Count(x => x.Kind == "matched"), rows.Count(x => x.Kind == "missing"), rows.Count(x => x.Kind == "extra")));
        }
        catch (Exception error) when (error is ArgumentException or FormatException or InvalidOperationException) { return Unavailable("invalid"); }
    }

    private static IReadOnlyList<ToolSequenceAlignmentRow> Align(IReadOnlyList<string> expected, IReadOnlyList<AefToolSequenceCall> observed, CancellationToken ct)
    {
        // At most 257 × 257 cells and 512 rows. Prefer a missing expected occurrence on ties.
        var lengths = new int[expected.Count + 1, observed.Count + 1];
        for (var i = expected.Count - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            for (var j = observed.Count - 1; j >= 0; j--)
                lengths[i, j] = string.Equals(expected[i], observed[j].Name, StringComparison.Ordinal)
                    ? lengths[i + 1, j + 1] + 1 : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);
        }
        var rows = new List<ToolSequenceAlignmentRow>(); int a = 0, b = 0;
        while (a < expected.Count || b < observed.Count)
        {
            ct.ThrowIfCancellationRequested();
            if (a < expected.Count && b < observed.Count && expected[a] == observed[b].Name) rows.Add(new("matched", a++, b++));
            else if (a < expected.Count && (b == observed.Count || lengths[a + 1, b] >= lengths[a, b + 1])) rows.Add(new("missing", a++, null));
            else rows.Add(new("extra", null, b++));
        }
        return rows.AsReadOnly();
    }
}

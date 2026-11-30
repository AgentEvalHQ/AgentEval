// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text.Json;
using AgentEval.Results;
using AgentEval.Results.Ingestion;
using AgentEval.Results.Integrity;
using AgentEval.Results.Observations;
using AgentEval.Results.Requirements;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;
using static AgentEval.Indexing.AefTraceViewportSnapshot;

namespace AgentEval.Indexing;

/// <summary>Prepares one bounded drawing projection from an explicitly bound sealed AEF run.</summary>
public interface IAefTraceViewportReader
{
    /// <summary>Choose an exact trace, or derive its identity from the exact recorded result link.</summary>
    AefTraceViewportSnapshot Read(string directory, string expectedRunHash, string? traceId, string? resultId,
        TrustPolicy? policy = null, CancellationToken cancellationToken = default);
}

/// <summary>Verifies privately captured source bytes and prepares a bounded viewport projection for a selected trace.</summary>
public sealed class AefTraceViewportReader : IAefTraceViewportReader
{
    private const int MaxScannedSpans = 100_000;
    private const int MaxMessages = 1024;
    private const int MaxRecordedLanes = 256;
    private static readonly OtlpIngestionLimits MessageLimits = new()
    {
        MaxDecodedBytes = AefLimits.MaxJsonBytes,
        MaxSpans = MaxScannedSpans,
        MaxItems = 1_000_000,
    };

    /// <inheritdoc />
    public AefTraceViewportSnapshot Read(string directory, string expectedRunHash, string? traceId, string? resultId,
        TrustPolicy? policy = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Hex(expectedRunHash, 64) || traceId is not null && !Hex(traceId, 32) ||
            resultId is not null && (resultId.Length is < 1 or > 1024 || resultId != resultId.Trim() || resultId.Any(char.IsControl)) ||
            traceId is null && resultId is null)
            throw new EvidenceIndexException("invalid-trace-viewport");

        try
        {
            using var snapshot = AefReadSnapshot.Capture(directory, new AefStagingOptions
            {
                MaxFiles = MaxSnapshotFiles, MaxBytes = MaxSnapshotBytes, MaxFileBytes = MaxSnapshotBytes,
            }, cancellationToken);
            var folder = AefRunFolder.Open(snapshot.FullName);
            var verification = AefRunVerifier.Verify(folder, new AefVerifyOptions { Policy = policy }, out var documents);
            cancellationToken.ThrowIfCancellationRequested();
            if (verification.Outcome != AefOutcome.Intact || verification.RunHash?.Value != expectedRunHash || documents is null)
                throw new EvidenceIndexException("invalid-trace-evidence");
            return ProjectSelection(folder, documents, traceId, resultId, expectedRunHash,
                AefRunFinalizer.SnapshotDigest(folder, cancellationToken), RequirementEvidenceReader.PolicyDigest(policy),
                cancellationToken);
        }
        catch (JsonException)
        {
            throw new EvidenceIndexException("invalid-trace-evidence");
        }
    }

    internal static AefTraceViewportSnapshot ProjectSelection(AefRunFolder folder, AefRunDocuments documents,
        string? traceId, string? resultId, string expectedRunHash, string snapshotDigest, string policyDigest,
        CancellationToken cancellationToken)
    {
        try
        {
            if (documents.Traces.Lines.Count > MaxMessages) throw Limit();

            string? linkedSpanId = null;
            if (resultId is not null)
            {
                var result = documents.Results.Objects.FirstOrDefault(line => AefNode.String(line.Value["resultId"]) == resultId).Value;
                if (result is null) throw Missing();
                var linkedTraceId = AefNode.String(result["traceLink"]?["traceId"])?.ToLowerInvariant();
                if (!Hex(linkedTraceId, 32) || traceId is not null && traceId != linkedTraceId) throw Missing();
                traceId = linkedTraceId;
                linkedSpanId = AefNode.String(result["traceLink"]?["spanId"])?.ToLowerInvariant();
            }
            return Project(documents, traceId!, resultId, linkedSpanId, expectedRunHash, snapshotDigest, policyDigest,
                new AefTraceSourceStamp(folder, cancellationToken), cancellationToken);
        }
        catch (OtlpIngestionException error)
        {
            throw new EvidenceIndexException(error.Code == "limit" ? "trace-viewport-limit" : "invalid-trace-evidence");
        }
        catch (JsonException)
        {
            throw new EvidenceIndexException("invalid-trace-evidence");
        }
    }

    private static AefTraceViewportSnapshot Project(AefRunDocuments documents, string traceId, string? resultId,
        string? linkedSpanId, string runHash, string snapshotDigest, string policyDigest, AefTraceSourceStamp source,
        CancellationToken cancellationToken)
    {
        var decoder = new OtlpJsonTraceDecoder(MessageLimits);
        var spans = new Dictionary<string, SpanRow>(StringComparer.Ordinal);
        var laneNames = new List<string?>();
        var laneIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var laneRows = new List<ImmutableArray<SpanRow>.Builder>();
        var scanned = 0;
        ulong? earliest = null;
        ulong? latest = null;
        var untimed = 0;

        foreach (var (_, value) in documents.Traces.Objects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = JsonSerializer.SerializeToUtf8Bytes(value);
            var batch = decoder.DecodeWithOriginal(message, out var original, cancellationToken);
            // Each raw span is a child of one shared document for this message. Cloning individual
            // spans would duplicate the backing data and add one document per row.
            var raw = Children(original, "resourceSpans")
                .Select(resource => Children(resource, "scopeSpans")
                    .Select(scope => Children(scope, "spans").ToArray()).ToArray()).ToArray();
            for (var resource = 0; resource < batch.Resources.Length; resource++)
            {
                var scopes = batch.Resources[resource].Scopes;
                for (var scope = 0; scope < scopes.Length; scope++)
                {
                    var decoded = scopes[scope].Spans;
                    if (decoded.Length > MaxScannedSpans - scanned) throw Limit();
                    scanned += decoded.Length;
                    for (var index = 0; index < decoded.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var span = decoded[index];
                        if (span.TraceId == traceId) Add(span, raw[resource][scope][index]);
                    }
                }
            }
        }
        if (spans.Count == 0 || linkedSpanId is not null && !spans.ContainsKey(linkedSpanId)) throw Missing();
        var lanes = laneRows.Select((rows, id) => new AefTraceViewportLane(id, laneNames[id], rows.Count,
            rows.Count(row => row.Start is null))).ToImmutableArray();
        var trace = new AefTraceViewportTrace(documents.RunId!, runHash, snapshotDigest, policyDigest, traceId, resultId,
            linkedSpanId, earliest is { } start ? FormatNanos(start) : null, latest is { } end ? FormatNanos(end) : null,
            spans.Count, untimed, lanes);
        return new(trace, laneRows.Select(rows => rows.ToImmutable()).ToImmutableArray(), spans, source);

        void Add(OtlpSpan span, JsonElement rawSpan)
        {
            var timed = HasTime(rawSpan, "startTimeUnixNano") && HasTime(rawSpan, "endTimeUnixNano") &&
                span.StartTimeUnixNano <= span.EndTimeUnixNano;
            var row = new SpanRow(span.SpanId, span.Name, span.Kind, span.Status?.Code,
                timed ? span.StartTimeUnixNano : null, timed ? span.EndTimeUnixNano : null, rawSpan);
            if (!spans.TryAdd(row.Id, row)) throw new EvidenceIndexException("invalid-trace-evidence");
            if (timed)
            {
                earliest = Math.Min(earliest ?? ulong.MaxValue, span.StartTimeUnixNano);
                latest = Math.Max(latest ?? 0, span.EndTimeUnixNano);
            }
            else untimed++;

            var agent = OtlpTraceNormalizer.AgentName(span);
            var key = agent ?? "";
            if (!laneIds.TryGetValue(key, out var lane))
            {
                if (laneRows.Count >= MaxRecordedLanes) throw Limit();
                lane = laneRows.Count;
                laneIds.Add(key, lane);
                laneNames.Add(key.Length == 0 ? null : agent);
                laneRows.Add(ImmutableArray.CreateBuilder<SpanRow>());
            }
            laneRows[lane].Add(row);
        }
    }

    private static bool HasTime(JsonElement span, string name) =>
        span.TryGetProperty(name, out var property) && property.ValueKind != JsonValueKind.Null;
    private static IEnumerable<JsonElement> Children(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    private static bool Hex(string? value, int length) =>
        value?.Length == length && value.All(char.IsAsciiHexDigitLower);
    private static EvidenceIndexException Missing() => new("trace-viewport-not-found");
    private static EvidenceIndexException Limit() => new("trace-viewport-limit");
}

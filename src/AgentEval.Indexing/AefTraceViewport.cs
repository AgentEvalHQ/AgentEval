// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using AgentEval.Results.Ingestion;
using AgentEval.Results.Runs;

namespace AgentEval.Indexing;

/// <summary>A viewport lane from a recorded agent name, or an unassigned lane when the field is missing or conflicting.</summary>
public sealed record AefTraceViewportLane(int Id, string? AgentName, int Spans, int UntimedSpans);

/// <summary>Identity, coverage and default time extent of one verified trace. Nanoseconds are decimal strings.</summary>
public sealed record AefTraceViewportTrace(string RunId, string RunHash, string SnapshotDigest, string PolicyDigest,
    string TraceId, string? SelectedResultId, string? SelectedSpanId, string? StartNanos, string? EndNanos,
    int SpanCount, int UntimedSpans, ImmutableArray<AefTraceViewportLane> Lanes);

/// <summary>Exact trace time window, pixel width and explicitly selected lanes. Empty lanes select all lanes within the budget.</summary>
public sealed record AefTraceViewportWindow(string StartNanos, string EndNanos, int PixelWidth, ImmutableArray<int> LaneIds);

/// <summary>A single visible span's lightweight label. Original fields and payload references are available by exact span identity.</summary>
public sealed record AefTraceViewportSpanLabel(string SpanId, string Name, int Kind, int? StatusCode);

/// <summary>One pixel bucket. A lone span at least three pixels wide has a label, otherwise the bucket is a fold.</summary>
public sealed record AefTraceViewportItem(int LaneId, int Pixel, int Count, string StartNanos, string EndNanos,
    ImmutableArray<int> Kinds, int? WorstStatus, bool HasUnknownStatus, AefTraceViewportSpanLabel? Span);

/// <summary>A bounded drawing response with all intersecting timed spans accounted for by its buckets.</summary>
public sealed record AefTraceViewportPage(AefTraceViewportWindow Window, int IntersectingSpans,
    ImmutableArray<AefTraceViewportItem> Items);

/// <summary>Exact OTLP span from the verified snapshot. The original JSON preserves missing times, raw status and event ordering.</summary>
public sealed record AefTraceViewportSpan(AefTraceSpanReference Reference, JsonElement RawSpan);

/// <summary>Exact event occurrence by trace, span and zero-based producer event ordinal.</summary>
public sealed record AefTraceViewportEvent(AefTraceSpanReference Span, int Ordinal, string Name, string? TimeNanos, JsonElement RawEvent);

/// <summary>Prepared projection of a single sealed trace. Own this snapshot only while the current selection is open.</summary>
public sealed class AefTraceViewportSnapshot
{
    private const int MaxPixels = 4096;
    private const int MaxLanes = 32;
    private const int MaxBuckets = 8192;
    internal const long MaxSnapshotBytes = 64L << 20;
    internal const int MaxSnapshotFiles = 4096;

    internal sealed record SpanRow(string Id, string Name, int Kind, int? StatusCode,
        ulong? Start, ulong? End, JsonElement Raw);

    private readonly ImmutableArray<ImmutableArray<SpanRow>> _lanes;
    private readonly IReadOnlyDictionary<string, SpanRow> _spans;

    internal AefTraceViewportSnapshot(AefTraceViewportTrace trace, ImmutableArray<ImmutableArray<SpanRow>> lanes,
        IReadOnlyDictionary<string, SpanRow> spans)
    {
        Trace = trace;
        _lanes = lanes;
        _spans = spans;
    }

    /// <summary>Detached metadata giving the exact verified source and all lanes.</summary>
    public AefTraceViewportTrace Trace { get; }

    /// <summary>Returns the bounded view of all intersecting timed reports in the selected lanes.</summary>
    public AefTraceViewportPage ReadViewport(AefTraceViewportWindow window, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (window is null || !TryNanos(window.StartNanos, out var from) || !TryNanos(window.EndNanos, out var to) ||
            from > to || window.PixelWidth is < 1 or > MaxPixels)
            throw new EvidenceIndexException("invalid-trace-viewport");
        var selection = window.LaneIds.IsDefaultOrEmpty
            ? Enumerable.Range(0, _lanes.Length).ToImmutableArray()
            : window.LaneIds;
        if (selection.Length > MaxLanes || window.PixelWidth * selection.Length > MaxBuckets)
            throw new EvidenceIndexException("trace-viewport-limit");
        if (selection.Distinct().Count() != selection.Length || selection.Any(id => id < 0 || id >= _lanes.Length))
            throw new EvidenceIndexException("invalid-trace-viewport");

        var items = ImmutableArray.CreateBuilder<AefTraceViewportItem>();
        var visible = 0;
        var range = Math.Max(1UL, to - from);
        foreach (var id in selection)
        {
            var buckets = new Bucket?[window.PixelWidth];
            foreach (var row in _lanes[id])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (row.Start is not { } start || row.End is not { } end || start > to || end < from) continue;
                var pixel = Math.Min(window.PixelWidth - 1,
                    (int)(((UInt128)Math.Max(start, from) - from) * (uint)window.PixelWidth / range));
                var wide = (UInt128)(Math.Min(end, to) - Math.Max(start, from)) * (uint)window.PixelWidth >= 3 * (UInt128)range;
                var bucket = buckets[pixel] ??= new Bucket();
                bucket.Add(row, start, end, wide);
                visible++;
            }
            for (var pixel = 0; pixel < buckets.Length; pixel++)
                if (buckets[pixel] is { } bucket) items.Add(bucket.ToItem(id, pixel));
        }
        return new(window with { LaneIds = selection }, visible, items.ToImmutable());
    }

    /// <summary>Returns original span JSON from the prepared snapshot by exact ID.</summary>
    public AefTraceViewportSpan? ReadSpan(string spanId) =>
        _spans.TryGetValue(spanId, out var row) ? new(new(Trace.TraceId, spanId), row.Raw) : null;

    /// <summary>Returns the original event at the supplied ordinal in the verified span.</summary>
    public AefTraceViewportEvent? ReadEvent(string spanId, int ordinal)
    {
        if (ordinal < 0 || !_spans.TryGetValue(spanId, out var row) ||
            !row.Raw.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array || ordinal >= events.GetArrayLength())
            return null;
        var item = events[ordinal];
        var name = item.TryGetProperty("name", out var label) && label.ValueKind == JsonValueKind.String ? label.GetString()! : "";
        string? time = null;
        if (item.TryGetProperty("timeUnixNano", out var original))
        {
            if (original.ValueKind == JsonValueKind.String &&
                ulong.TryParse(original.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                time = FormatNanos(value);
            else if (original.ValueKind == JsonValueKind.Number && original.TryGetUInt64(out var numeric))
                time = FormatNanos(numeric);
        }
        return new(new(Trace.TraceId, spanId), ordinal, name, time, item);
    }

    /// <summary>Confirms source bytes, including the seal and overlays, still match the prepared snapshot within the same budgets.</summary>
    public bool MatchesSource(string directory, CancellationToken cancellationToken = default)
    {
        var folder = AefRunFolder.Open(directory);
        if (folder.PathProblems.Count != 0 || folder.OverlayIrregular.Count != 0 || folder.OverlaysOverLimit ||
            folder.Files.Count > MaxSnapshotFiles)
            return false;
        long bytes = 0;
        foreach (var path in folder.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var size = folder.Size(path);
            if (size > MaxSnapshotBytes - bytes) return false;
            bytes += size;
        }
        return AefRunFinalizer.SnapshotDigest(folder, cancellationToken) == Trace.SnapshotDigest;
    }

    internal static string FormatNanos(ulong value) => value.ToString(CultureInfo.InvariantCulture);
    private static bool TryNanos(string? value, out ulong number) =>
        ulong.TryParse(value is { Length: <= 20 } ? value : null, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
        value == FormatNanos(number);

    private sealed class Bucket
    {
        private ulong _start = ulong.MaxValue;
        private ulong _end;
        private int _count;
        private int _kindMask;
        private int? _worstStatus;
        private bool _unknownStatus;
        private SpanRow? _label;

        internal void Add(SpanRow row, ulong start, ulong end, bool wide)
        {
            _start = Math.Min(_start, start);
            _end = Math.Max(_end, end);
            _label = ++_count == 1 && wide ? row : null;
            _kindMask |= 1 << (row.Kind is >= 0 and <= 5 ? row.Kind + 1 : 0);
            if (row.StatusCode is >= 0 and <= 2 and var status)
                _worstStatus = Math.Max(_worstStatus ?? 0, status);
            else if (row.StatusCode.HasValue) _unknownStatus = true;
        }

        internal AefTraceViewportItem ToItem(int laneId, int pixel) => new(laneId, pixel, _count,
            FormatNanos(_start), FormatNanos(_end), [.. Enumerable.Range(-1, 7).Where(kind => (_kindMask & (1 << (kind + 1))) != 0)],
            _worstStatus, _unknownStatus, _label is { } row ? new(row.Id, row.Name, row.Kind, row.StatusCode) : null);
    }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace AgentEval.RecordedTools;

// Sample-local OTLP encoding of completed Activities, never reconstruction from a tool-call list.
internal sealed class ActivityRecording : IDisposable
{
    internal const string SourceName = "AgentEval.RecordedTools";
    internal static readonly ActivitySource Source = new(SourceName, "1.0");
    private readonly ActivityListener _listener;
    private readonly List<(string Name, string? Version, JsonObject Span)> _spans = [];
    private readonly object _gate = new();
    private readonly int _limit;
    private bool _overflow;

    internal ActivityRecording(int limit)
    {
        _limit = limit;
        _listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name is SourceName or RecordedToolAgent.TelemetrySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = Stopped,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    internal int Count { get { lock (_gate) return _spans.Count; } }
    private void Stopped(Activity a)
    {
        lock (_gate)
        {
            if (_spans.Count >= _limit) { _overflow = true; return; }
            var span = new JsonObject
            {
                ["traceId"] = a.TraceId.ToHexString(), ["spanId"] = a.SpanId.ToHexString(),
                ["name"] = a.DisplayName, ["kind"] = (int)a.Kind + 1,
                ["startTimeUnixNano"] = Nanos(a.StartTimeUtc), ["endTimeUnixNano"] = Nanos(a.StartTimeUtc.Add(a.Duration)),
                ["attributes"] = Attributes(a.TagObjects),
                ["status"] = new JsonObject { ["code"] = a.Status switch { ActivityStatusCode.Error => 2, ActivityStatusCode.Ok => 1, _ => 0 } },
                ["events"] = new JsonArray(a.Events.Select(e => (JsonNode)new JsonObject
                {
                    ["name"] = e.Name, ["timeUnixNano"] = Nanos(e.Timestamp.UtcDateTime), ["attributes"] = Attributes(e.Tags),
                }).ToArray()),
                ["links"] = new JsonArray(a.Links.Select(l => (JsonNode)new JsonObject
                {
                    ["traceId"] = l.Context.TraceId.ToHexString(), ["spanId"] = l.Context.SpanId.ToHexString(),
                    ["attributes"] = Attributes(l.Tags ?? []),
                }).ToArray()),
            };
            if (a.ParentSpanId != default) span["parentSpanId"] = a.ParentSpanId.ToHexString();
            if (a.StatusDescription is { } description) span["status"]!["message"] = description;
            _spans.Add((a.Source.Name, a.Source.Version, span));
        }
    }

    internal JsonObject ToOtlp()
    {
        lock (_gate)
        {
            if (_overflow) throw new InvalidOperationException("Recording span budget exceeded; refuse silent truncation.");
            return new JsonObject { ["resourceSpans"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject { ["attributes"] = Attributes([new("service.name", "AgentEval.RecordedTools")]) },
                ["scopeSpans"] = new JsonArray(_spans.GroupBy(s => (s.Name, s.Version)).Select(g => (JsonNode)new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = g.Key.Name, ["version"] = g.Key.Version },
                    ["spans"] = new JsonArray(g.Select(s => (JsonNode)s.Span.DeepClone()).ToArray()),
                }).ToArray()),
            }) };
        }
    }

    private static string Nanos(DateTime utc) => checked((utc.Ticks - DateTime.UnixEpoch.Ticks) * 100).ToString(CultureInfo.InvariantCulture);
    private static JsonArray Attributes(IEnumerable<KeyValuePair<string, object?>> tags) => new(tags.Where(t => t.Value is not null)
        .Select(t => (JsonNode)new JsonObject { ["key"] = t.Key, ["value"] = Value(t.Value!) }).ToArray());
    private static JsonObject Value(object value) => value switch
    {
        string s => new() { ["stringValue"] = s }, bool b => new() { ["boolValue"] = b },
        byte or sbyte or short or ushort or int or uint or long or ulong => new() { ["intValue"] = Convert.ToString(value, CultureInfo.InvariantCulture) },
        float or double or decimal => new() { ["doubleValue"] = Convert.ToDouble(value, CultureInfo.InvariantCulture) },
        IEnumerable values => new() { ["arrayValue"] = new JsonObject { ["values"] = new JsonArray(values.Cast<object>().Select(v => (JsonNode)Value(v)).ToArray()) } },
        _ => throw new NotSupportedException("Unsupported Activity attribute type: " + value.GetType().Name),
    };
    public void Dispose() => _listener.Dispose();
}

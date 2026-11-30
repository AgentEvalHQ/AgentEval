// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json.Nodes;
using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Signatures;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    private TraceViewportQueryService Viewports(IAefTraceTrialReader? reader = null) =>
        new(new SqliteEvidenceSourceLookup(Options), new AefTraceViewportReader(), [Root], null, reader ?? new AefLineageReader());

    [Fact]
    public void TraceViewport_Sealed100000Spans_FoldsEveryTimedSpanAndReturnsExactEvent()
    {
        const int count = 100_000;
        const ulong origin = 9_007_199_254_740_993UL;
        var messages = new JsonObject[100];
        for (var batch = 0; batch < messages.Length; batch++)
        {
            var spans = new JsonArray();
            for (var index = batch * 1000 + 1; index <= (batch + 1) * 1000; index++)
            {
                var at = origin + (ulong)index * 1000;
                var span = new JsonObject
                {
                    ["traceId"] = TraceId, ["spanId"] = index.ToString("x16", CultureInfo.InvariantCulture),
                    ["name"] = "SYNTHETIC RI7 span", ["kind"] = 1,
                    ["startTimeUnixNano"] = at.ToString(CultureInfo.InvariantCulture),
                    ["endTimeUnixNano"] = (at + 10).ToString(CultureInfo.InvariantCulture),
                };
                if (index == 2)
                {
                    span["status"] = new JsonObject { ["code"] = 2 };
                    span["events"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "SYNTHETIC marker", ["timeUnixNano"] = at.ToString(CultureInfo.InvariantCulture),
                    });
                }
                spans.Add(span);
            }
            messages[batch] = new JsonObject
            {
                ["resourceSpans"] = new JsonArray(new JsonObject
                {
                    ["scopeSpans"] = new JsonArray(new JsonObject { ["spans"] = spans }),
                }),
            };
        }
        var run = WriteTrace("viewport-100000", messages);
        Assert.Equal(QueryState.ResourceLimit, Traces().Read(new(run.Id, ViewAt, run.ResultId)).State);
        var opened = Viewports().Open(new(run.Id, ViewAt, ResultId: run.ResultId));
        Assert.Equal(QueryState.Available, opened.State);
        var session = Assert.IsAssignableFrom<ITraceViewportSession>(opened.Data);
        var trace = session.Selection.Trace;
        Assert.Equal(count, trace.SpanCount);
        Assert.Equal(0, trace.UntimedSpans);
        Assert.Equal(TraceId, trace.TraceId);
        Assert.Equal(ChildSpan, trace.SelectedSpanId);
        Assert.Equal(run.ResultId, trace.SelectedResultId);
        var request = new TraceViewportRequest(run.Id, ViewAt, ResultId: run.ResultId, Expected: session.Selection.Binding);
        var trial = Assert.IsType<PreparedTraceTrial>(Viewports().PrepareTrial(request).Data);
        Assert.Equal(QueryReportJson.Digest(Lineage().Read(new(run.Id, ViewAt, session.Selection.Binding)).Data!), QueryReportJson.Digest(trial.Graph));
        var independentDetail = new ResultDetailQueryService(new SqliteEvidenceSourceLookup(Options),
            new AefResultDetailReader(), [Root]).Result(run.Id, run.ResultId, ViewAt);
        Assert.Equal(QueryReportJson.Digest(independentDetail.Data!), QueryReportJson.Digest(trial.Detail));
        Assert.Equal(QueryReportJson.Digest(trace), QueryReportJson.Digest(trial.Session.Selection.Trace));
        var initial = Assert.IsType<RecordedExplanation>(RecordedExplanations().Read(
            new(run.Id, ViewAt, session.Selection.Binding)).Data);
        var initialTrace = Assert.IsAssignableFrom<ITraceViewportFoldSession>(initial.PreparedTrace);
        Assert.Equal(run.ResultId, initial.Reference.Id);
        Assert.Equal(QueryReportJson.Digest(trace), QueryReportJson.Digest(initialTrace.Selection.Trace));
        Assert.Equal(QueryState.InvalidRequest, Viewports().PrepareTrial(request with { Expected = null }).State);
        Assert.Equal(QueryState.StaleCursor, Viewports().PrepareTrial(request with
        {
            Expected = session.Selection.Binding with { IndexGeneration = session.Selection.Binding.IndexGeneration + 1 },
        }).State);
        var window = new AefTraceViewportWindow(trace.StartNanos!, trace.EndNanos!, 1340, []);
        var outcome = session.ReadViewport(window);
        Assert.Equal(QueryState.Available, outcome.State);
        Assert.Equal(session.Selection.Binding, outcome.Data!.Binding);
        var page = outcome.Data.Value;
        Assert.Equal(count, page.IntersectingSpans);
        Assert.Equal(count, page.Items.Sum(item => item.Count));
        Assert.InRange(page.Items.Length, 1, window.PixelWidth);
        Assert.Contains(page.Items, item => item.WorstStatus == 2 && item.Count > 1 && item.Span is null);

        var fold = page.Items.Single(item => item.Pixel == 0 && item.WorstStatus == 2);
        var foldSession = Assert.IsAssignableFrom<ITraceViewportFoldSession>(trial.Session);
        var foldRequest = new AefTraceFoldRequest(page.Window, fold.LaneId, fold.Pixel, PageSize: 24);
        var members = new List<AefTraceFoldMember>();
        int? next = 0;
        do
        {
            var answer = foldSession.ReadFold(foldRequest with { Offset = next.Value });
            Assert.Equal(QueryState.Available, answer.State);
            Assert.Equal(trial.Session.Selection.Binding, answer.Data!.Binding);
            var group = answer.Data.Value;
            Assert.Equal(fold.Count, group.Total);
            Assert.InRange(group.Members.Length, 1, foldRequest.PageSize);
            members.AddRange(group.Members);
            next = group.NextOffset;
        } while (next is not null);
        Assert.Equal(fold.Count, members.Count);
        Assert.Equal(Enumerable.Range(1, fold.Count).Select(id => id.ToString("x16", CultureInfo.InvariantCulture)),
            members.Select(member => member.Span.SpanId));
        var exactMember = Assert.Single(members, member => member.Span.SpanId == ChildSpan);
        Assert.Equal((origin + 2000).ToString(CultureInfo.InvariantCulture), exactMember.StartNanos);
        Assert.Equal(QueryState.Available, foldSession.ReadSpan(exactMember.Span.SpanId).State);
        Assert.Equal(QueryState.NotFound, foldSession.ReadFold(foldRequest with { Offset = fold.Count }).State);
        Assert.Equal(QueryState.InvalidRequest, foldSession.ReadFold(foldRequest with { Pixel = page.Window.PixelWidth }).State);
        Assert.Equal(QueryState.InvalidRequest, foldSession.ReadFold(foldRequest with { LaneId = -1 }).State);
        Assert.Equal(QueryState.InvalidRequest, foldSession.ReadFold(foldRequest with { PageSize = 101 }).State);

        var eventResult = session.ReadEvent(ChildSpan, 0);
        Assert.Equal(QueryState.Available, eventResult.State);
        Assert.Equal((origin + 2000).ToString(CultureInfo.InvariantCulture), eventResult.Data!.Value.TimeNanos);
        Assert.Equal("SYNTHETIC marker", eventResult.Data!.Value.RawEvent.GetProperty("name").GetString());
        Assert.Equal((origin + 2000).ToString(CultureInfo.InvariantCulture), eventResult.Data.Value.RawEvent.GetProperty("timeUnixNano").GetString());
        Assert.Equal(QueryState.NotFound, session.ReadEvent(ChildSpan, 1).State);
        Assert.Equal(QueryState.NotFound, session.ReadSpan("ffffffffffffffff").State);
        Assert.DoesNotContain("rawSpan", QueryReportJson.Encode(outcome.Data).ToJsonString());
        Assert.DoesNotContain(run.Directory, QueryReportJson.Encode(eventResult.Data).ToJsonString());

        // A same-length change in the last chunk must invalidate the whole prepared source,
        // including exact detail for an earlier span. Restore the timestamp to rule out stamp-only checks.
        var capture = Path.Combine(run.Directory, "traces.otlp.jsonl");
        var lastWrite = File.GetLastWriteTimeUtc(capture);
        long offset = -1;
        byte original = 0;
        void ChangeCapture()
        {
            using (var file = File.Open(capture, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(file.Length > 2 * (1 << 20));
                offset = file.Length - 24;
                file.Position = offset;
                original = (byte)file.ReadByte();
                file.Position = offset;
                file.WriteByte((byte)(original ^ 1));
            }
            File.SetLastWriteTimeUtc(capture, lastWrite);
        }
        var changedBeforePublication = Viewports(new TraceTrialReaderWithCallback(ChangeCapture)).PrepareTrial(request);
        Assert.Equal(QueryState.StaleCursor, changedBeforePublication.State);
        Assert.Null(changedBeforePublication.Data);
        Assert.True(offset >= 0);
        Assert.Equal(QueryState.StaleCursor, session.ReadViewport(window).State);
        Assert.Equal(QueryState.StaleCursor, session.ReadEvent(ChildSpan, 0).State);
        Assert.Equal(QueryState.StaleCursor, trial.Session.ReadEvent(ChildSpan, 0).State);
        Assert.Equal(QueryState.StaleCursor, foldSession.ReadFold(foldRequest).State);
        using (var file = File.Open(capture, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            file.Position = offset;
            file.WriteByte(original);
        }
        File.SetLastWriteTimeUtc(capture, lastWrite);
        Assert.Equal(QueryState.Available, session.ReadEvent(ChildSpan, 0).State);
    }

    private sealed class TraceTrialReaderWithCallback(Action callback) : IAefTraceTrialReader
    {
        public VerifiedAefTraceTrial? ReadTraceTrial(string directory, string expectedRunHash, string resultId,
            AefTime at, AefLineageLimits limits, TrustPolicy? policy, CancellationToken cancellationToken)
        {
            var trial = new AefLineageReader().ReadTraceTrial(directory, expectedRunHash, resultId, at, limits, policy, cancellationToken);
            callback();
            return trial;
        }
    }

    [Fact]
    public void TraceViewport_LaneFiltersAndBucketBudget_KeepAllSelectedSpansWithinTheBound()
    {
        var messages = TraceMessages();
        var spans = messages.SelectMany(message => message["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray()).ToArray();
        for (var index = 0; index < spans.Length; index++)
        {
            var span = spans[index]!;
            span["attributes"] ??= new JsonArray();
            span["attributes"]!.AsArray().Add(new JsonObject
            {
                ["key"] = "gen_ai.agent.name", ["value"] = new JsonObject { ["stringValue"] = $"SYNTHETIC lane {index}" },
            });
        }
        var run = WriteTrace("viewport-lanes", messages);
        var session = Viewports().Open(new(run.Id, ViewAt, ResultId: run.ResultId)).Data!;
        Assert.Equal(3, session.Selection.Trace.Lanes.Length);
        var lane = Assert.Single(session.Selection.Trace.Lanes, item => item.AgentName == "SYNTHETIC lane 1");
        var view = new AefTraceViewportWindow("0", "18446744073709551615", 4096, []);
        Assert.Equal(QueryState.ResourceLimit, session.ReadViewport(view).State);
        var selected = session.ReadViewport(view with { LaneIds = [lane.Id] });
        Assert.Equal(QueryState.Available, selected.State);
        Assert.Equal(1, selected.Data!.Value.IntersectingSpans);
        Assert.Equal(lane.Id, Assert.Single(selected.Data.Value.Items).LaneId);
    }

    [Fact]
    public void TraceViewport_ExactBoundsAndMissingTiming_KeepUnsignedPrecisionAndTypedAbsence()
    {
        var messages = TraceMessages();
        var scope = messages[1]["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray();
        scope.Add(new JsonObject { ["traceId"] = TraceId, ["spanId"] = "0000000000000004", ["name"] = "SYNTHETIC untimed" });
        var run = WriteTrace("viewport-exact", messages);
        var service = Viewports();
        var session = service.Open(new(run.Id, ViewAt, TraceId, run.ResultId)).Data!;
        Assert.Equal("18446744073709551615", session.Selection.Trace.EndNanos);
        Assert.Equal(1, session.Selection.Trace.UntimedSpans);
        Assert.Equal("0", session.Selection.Trace.StartNanos);
        var window = new AefTraceViewportWindow("9007199254740993", "18446744073709551615", 300, []);
        var page = session.ReadViewport(window).Data!.Value;
        var item = Assert.Single(page.Items);
        Assert.Equal(ChildSpan, item.Span!.SpanId);
        Assert.Equal("9007199254740993", item.StartNanos);
        Assert.Equal("18446744073709551615", item.EndNanos);
        Assert.Equal(QueryState.Available, session.ReadSpan("0000000000000004").State);
        Assert.Equal(QueryState.InvalidRequest, session.ReadViewport(window with { StartNanos = "01" }).State);
        Assert.Equal(QueryState.InvalidRequest, session.ReadViewport(window with { LaneIds = [0, 0] }).State);
        Assert.Equal(QueryState.InvalidRequest, session.ReadSpan("A000000000000001").State);
        Assert.Equal(QueryState.NotFound, service.Open(new(run.Id, ViewAt, new string('a', 32), run.ResultId)).State);
        Assert.Equal(QueryState.NotFound, service.Open(new(run.Id, ViewAt, ResultId: "r_missing")).State);
        var narrow = session.ReadViewport(window with { StartNanos = window.EndNanos }).Data!.Value;
        Assert.Equal(1, narrow.IntersectingSpans);
        Assert.Null(Assert.Single(narrow.Items).Span);
    }

    [Fact]
    public void TraceViewport_SourceChangedWithoutNewIndex_RefusesPreparedViewportSpanAndEvent()
    {
        var run = WriteTrace("viewport-mutated");
        var service = Viewports();
        var session = service.Open(new(run.Id, ViewAt, ResultId: run.ResultId)).Data!;
        var window = new AefTraceViewportWindow("0", "20", 20, []);
        var trace = Path.Combine(run.Directory, "traces.otlp.jsonl");
        var text = File.ReadAllText(trace);
        var originalWriteTime = File.GetLastWriteTimeUtc(trace);
        File.WriteAllText(trace, text.Replace("recorded event", "different text", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(trace, originalWriteTime);
        Assert.Equal(QueryState.StaleCursor, session.ReadViewport(window).State);
        Assert.Equal(QueryState.StaleCursor, session.ReadSpan(ChildSpan).State);
        Assert.Equal(QueryState.StaleCursor, session.ReadEvent(ChildSpan, 0).State);
        Assert.Equal(QueryState.Unavailable, service.Open(new(run.Id, ViewAt, ResultId: run.ResultId)).State);
    }

    [Fact]
    public void TraceViewport_IndexGenerationChanged_RefusesOldSessionAndExpectedBinding()
    {
        var run = WriteTrace("viewport-original");
        var service = Viewports();
        var session = service.Open(new(run.Id, ViewAt, ResultId: run.ResultId)).Data!;
        _ = WriteTrace("viewport-unrelated-index-change");
        Assert.Equal(QueryState.StaleCursor, session.ReadSpan(ChildSpan).State);
        Assert.Equal(QueryState.StaleCursor, service.Open(new(run.Id, ViewAt, ResultId: run.ResultId, Expected: session.Selection.Binding)).State);
        Assert.Equal(QueryState.Available, service.Open(new(run.Id, ViewAt, ResultId: run.ResultId)).State);
    }
}

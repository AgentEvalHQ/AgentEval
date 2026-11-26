// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text;
using AgentEval.Providers;
using AgentEval.Results.Observations;
using Microsoft.Extensions.AI;
using AgentEval.Models;

namespace AgentEval.RecordedTools.Tests;

// Activity listeners observe process-wide sources; recorder tests share one serial collection.
[Collection("Recorded activity sources")]
public sealed class RecordingBoundaryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToolSequence_RepeatedNamesAndAmbiguousSpanId_OnlyUniqueRecordedCallIdGetsALink(bool ambiguous)
    {
        using var recording = new ActivityRecording(8);
        string trace, first;
        using (var activity = ActivityRecording.Source.StartActivity("same tool name")!)
        { activity.SetTag("gen_ai.tool.call.id", "first"); trace = activity.TraceId.ToHexString(); first = activity.SpanId.ToHexString(); }
        using (var activity = ActivityRecording.Source.StartActivity("same tool name")!) activity.SetTag("gen_ai.tool.call.id", ambiguous ? "first" : "second");
        using (ActivityRecording.Source.StartActivity("same tool name without ID")) { }
        var report = new ToolUsageReport();
        report.AddCall(new() { Name = "read", CallId = "first", Order = 1, WasExecuted = true, Result = "retryable" });
        report.AddCall(new() { Name = "read", CallId = "second", Order = 2, WasExecuted = true, Result = 21 });
        var decoded = new OtlpJsonTraceDecoder().Decode(Encoding.UTF8.GetBytes(recording.ToOtlp().ToJsonString()));
        var sequence = RecordedToolSequence.Capture(["read", "read"], report, decoded);
        Assert.Equal(2, sequence.Observed!.Count);
        if (ambiguous) Assert.All(sequence.Observed, call => Assert.Null(call.Span));
        else { Assert.Equal(trace, sequence.Observed[0].Span!.TraceId); Assert.Equal(first, sequence.Observed[0].Span!.SpanId); Assert.NotEqual(first, sequence.Observed[1].Span!.SpanId); }
    }

    [Fact]
    public void ToOtlp_CompletedActivity_PreservesIdentityParentTimingStatusAndEvent()
    {
        using var recording = new ActivityRecording(8);
        string trace, rootId, childId;
        using (var root = ActivityRecording.Source.StartActivity("test root")!)
        {
            trace = root.TraceId.ToHexString();rootId = root.SpanId.ToHexString();
            using var child = ActivityRecording.Source.StartActivity("test child")!;childId = child.SpanId.ToHexString();
            child.SetTag("observed.count", 9007199254740993L);child.SetStatus(ActivityStatusCode.Error, "controlled error");child.AddEvent(new("observed.error"));
        }
        var spans = recording.ToOtlp()["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray();
        Assert.Equal(2, spans.Count);var row = spans.Single(s => (string?)s!["spanId"] == childId)!;
        Assert.Equal(trace, (string?)row["traceId"]);Assert.Equal(rootId, (string?)row["parentSpanId"]);
        Assert.True(long.Parse((string)row["endTimeUnixNano"]!) >= long.Parse((string)row["startTimeUnixNano"]!));
        Assert.Equal(2, (int)row["status"]!["code"]!);Assert.Equal("observed.error", (string?)row["events"]![0]!["name"]);
        Assert.Equal("9007199254740993", (string?)row["attributes"]![0]!["value"]!["intValue"]);
        var decoded = new OtlpJsonTraceDecoder().Decode(Encoding.UTF8.GetBytes(recording.ToOtlp().ToJsonString()));
        Assert.Equal(2, decoded.Resources.Single().Scopes.Single().Spans.Length);
    }

    [Fact]
    public void ToOtlp_IdenticalRepeatedSdkAttribute_ExportsOneExactValueAndDecodes()
    {
        using var recording = new ActivityRecording(8);
        using (var activity = ActivityRecording.Source.StartActivity("negotiated model call")!)
        {
            activity.AddTag("openai.api.type", "chat_completions");
            activity.AddTag("openai.api.type", "chat_completions");
        }
        var data = recording.ToOtlp();
        var span = data["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!;
        Assert.Single(span["attributes"]!.AsArray());
        var decoded = new OtlpJsonTraceDecoder().Decode(Encoding.UTF8.GetBytes(data.ToJsonString()));
        Assert.Single(decoded.Resources.Single().Scopes.Single().Spans);
    }

    [Fact]
    public void ToOtlp_ConflictingRepeatedAttribute_RefusesRatherThanChoosingAValue()
    {
        using var recording = new ActivityRecording(8);
        using (var activity = ActivityRecording.Source.StartActivity("conflicting tags")!)
        {
            activity.AddTag("observed.value", "one");activity.AddTag("observed.value", "two");
        }
        Assert.Throws<InvalidOperationException>(() => recording.ToOtlp());
    }

    [Fact]
    public void ToOtlp_UnsupportedAttributeType_RefusesWithoutThrowingFromInstrumentation()
    {
        using var recording = new ActivityRecording(8);
        using (var activity = ActivityRecording.Source.StartActivity("unsupported tag")!) activity.AddTag("unsupported", new object());
        Assert.Throws<InvalidOperationException>(() => recording.ToOtlp());
    }

    [Fact]
    public void ToOtlp_RecordingBudgetExceeded_RefusesTruncatedExport()
    {
        using var recording = new ActivityRecording(1);
        using (ActivityRecording.Source.StartActivity("first")) { }
        using (ActivityRecording.Source.StartActivity("second")) { }
        Assert.Throws<InvalidOperationException>(() => recording.ToOtlp());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tools_DeclaredFaultSchedule_RecordsActualFileReadRecoveryOrOutage(bool persistent)
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        await File.WriteAllTextAsync(file, "{\"value\":21}");
        try
        {
            using var cancellation = new CancellationTokenSource();using var recording = new ActivityRecording(8);
            var tools = new LocalTools(file, persistent, 4, cancellation);var functions = tools.Functions().Cast<AIFunction>().ToArray();
            var first = ((JsonElement)(await functions[0].InvokeAsync(new AIFunctionArguments()))!).GetString()!;
            var second = ((JsonElement)(await functions[0].InvokeAsync(new AIFunctionArguments()))!).GetString()!;
            Assert.Equal("unavailable", (string?)JsonNode.Parse(first)!["status"]);
            Assert.Equal(persistent ? "unavailable" : "ok", (string?)JsonNode.Parse(second)!["status"]);
            Assert.Equal(new[] { "read_calibration", "read_calibration" }, tools.Order);
            if (!persistent) Assert.Equal(21, (int)JsonNode.Parse(second)!["value"]!);
            Assert.Equal(2, recording.Count);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Tools_ExecutionLimit_StopsBeforeAnotherBodyAndCancelsTrial()
    {
        using var cancellation = new CancellationTokenSource();using var recording = new ActivityRecording(8);
        var tools = new LocalTools("unused", false, 1, cancellation);var function = (AIFunction)tools.Functions()[0];
        await function.InvokeAsync(new AIFunctionArguments());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await function.InvokeAsync(new AIFunctionArguments()));
        Assert.True(cancellation.IsCancellationRequested);Assert.Single(tools.Order);Assert.Equal(1, recording.Count);
    }

    [Fact]
    public async Task Provider_MissingOrExcessTokenCap_RefusesBeforeAnyTransportRequest()
    {
        var settings = new InferenceProviderSettings(InferenceProvider.OpenAICompatible, "openai-compatible", "local", new Uri("http://127.0.0.1:1/v1"), null, "controlled", null, null, InferenceProviderSelection.Explicit, null);
        using var provider = BoundedProvider.Create(settings, "unused", 6, 6, 128);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetResponseAsync([], new ChatOptions()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetResponseAsync([], new ChatOptions { MaxOutputTokens = 129 }));
        Assert.Equal(0, provider.Transport.Requests);
    }
}

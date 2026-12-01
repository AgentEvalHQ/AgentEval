// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Models;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Integrity;
using AgentEval.Results.Writing;

namespace AgentEval.Results.Adapters.Tests.Native;

public sealed class AefEvalRecordingTests : IDisposable
{
    private readonly string _out = AefTestRuns.TempPath("eval-recording");
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
    private const string Trace = "4bf92f3577b34da6a3ce929d0e0e4736"; // DevSkim: ignore DS173237 — W3C Trace Context example id
    private const string Span = "00f067aa0ba902b7";

    public void Dispose() => AefTestRuns.Delete(_out);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddWithTrace_SingleCase_PreservesExactLinkAndRecordedTelemetry(bool capture)
    {
        using var session = AefEvalWriter.Start(_out, Options(capture), Start);
        var traces = Recording(Trace, Span);
        session.AddTraces(traces);
        session.AddWithTrace(Result(true), "c1", new(Trace, Span), content: new() { Input = "go", Output = "done" });
        var (directory, hash) = session.Complete(Start.AddSeconds(2));
        var root = Assert.Single(AefTestRuns.Results(directory));
        Assert.Equal(Trace, (string?)root["traceLink"]?["traceId"]);
        Assert.Equal(Span, (string?)root["traceLink"]?["spanId"]);
        Assert.Equal(traces.ToJsonString(), JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "traces.otlp.jsonl")))!.ToJsonString());
        Assert.NotNull(hash);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
        if (AefTestRuns.ReferenceVerify(directory) is { } reference) Assert.Equal("intact", (string?)reference["outcome"]);
        Assert.Throws<InvalidOperationException>(() => session.AddTraces(traces));
        Assert.Throws<InvalidOperationException>(() => session.AddWithTrace(Result(true), "c2", new(Trace, Span)));
    }

    [Fact]
    public void AddWithTrace_MixedTrials_RetainsEachExecutionAndNoGuessedRollupSpan()
    {
        using var session = AefEvalWriter.Start(_out, Options(false), Start, plannedTrials: 3, requirePasses: 2);
        for (var i = 0; i < 3; i++)
        {
            var trace = (i + 1).ToString("x32");
            var span = (i + 1).ToString("x16");
            session.AddTraces(Recording(trace, span));
            session.AddWithTrace(Result(i != 1), "c1", new(trace, span));
        }
        var (directory, _) = session.Complete(Start.AddSeconds(2));
        var lines = AefTestRuns.Results(directory);
        var trials = lines.Where(l => l["trial"] is not null).OrderBy(l => (int)l["trial"]!).ToArray();
        Assert.Equal(3, trials.Length);
        Assert.Equal(new[] { "passed", "failed", "passed" }, trials.Select(t => (string?)t["state"]));
        Assert.Equal(Enumerable.Range(1, 3).Select(i => i.ToString("x32")), trials.Select(t => (string?)t["traceLink"]?["traceId"]));
        var rollup = Assert.Single(lines, l => l["trials"] is not null);
        Assert.Null(rollup["traceLink"]);
        Assert.Equal("passed", (string?)rollup["state"]);
        Assert.False((bool)rollup["trials"]!["agree"]!);
        Assert.Equal(3, File.ReadAllLines(Path.Combine(directory, "traces.otlp.jsonl")).Length);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
        if (AefTestRuns.ReferenceVerify(directory) is { } reference) Assert.Equal("intact", (string?)reference["outcome"]);
    }

    [Fact]
    public void AddTraces_ContentOff_RejectsContentAndDoesNotAppendRejectedMessage()
    {
        using var session = AefEvalWriter.Start(_out, Options(false), Start);
        var traces = Recording(Trace, Span);
        traces["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!["attributes"] = new JsonArray
        {
            new JsonObject { ["key"] = "gen_ai.input.messages", ["value"] = new JsonObject { ["stringValue"] = "private input" } }
        };
        Assert.Throws<AefInputException>(() => session.AddTraces(traces));
        session.Add(Result(true), "c1");
        var (directory, _) = session.Complete(Start.AddSeconds(1));
        Assert.False(File.Exists(Path.Combine(directory, "traces.otlp.jsonl")));
        Assert.DoesNotContain("private input", string.Concat(Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(File.ReadAllText)));
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddWithTrace_UnrecordedExactReference_RefusesCompletion(bool wrongSpan)
    {
        using var session = AefEvalWriter.Start(_out, Options(false), Start);
        session.AddTraces(Recording(Trace, Span));
        session.AddWithTrace(Result(true), "c1", wrongSpan ? new(Trace, "1111111111111111") : new("11111111111111111111111111111111", Span)); // DevSkim: ignore DS173237 — invalid synthetic trace identity
        Assert.Throws<AefInputException>(() => session.Complete(Start.AddSeconds(1)));
        Assert.False(File.Exists(Path.Combine(session.Directory, "seal.json")));
    }

    [Fact]
    public void AddWithTrace_NoLocalRecording_PreservesExternalReferenceWithoutFabrication()
    {
        using var session = AefEvalWriter.Start(_out, Options(false), Start);
        session.AddWithTrace(Result(true), "c1", new(Trace, Span));
        var (directory, _) = session.Complete(Start.AddSeconds(1));
        Assert.False(File.Exists(Path.Combine(directory, "traces.otlp.jsonl")));
        var root = Assert.Single(AefTestRuns.Results(directory));
        Assert.Equal(Span, (string?)root["traceLink"]?["spanId"]);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
    }

    [Fact]
    public void AddWithTrace_DisposedSession_RefusesWrites()
    {
        var session = AefEvalWriter.Start(_out, Options(false), Start);
        session.Dispose();
        Assert.Throws<ObjectDisposedException>(() => session.AddTraces(Recording(Trace, Span)));
        Assert.Throws<ObjectDisposedException>(() => session.AddWithTrace(Result(true), "c1", new(Trace, Span)));
    }

    private static TestResult Result(bool passed) => new() { TestName = "controlled", Passed = passed, Score = passed ? 100 : 0, ActualOutput = "done" };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddMetrics_ExplicitJudgeSpan_RetainsStructuralLinkAndIndependentCaseRoot(bool capture)
    {
        const string judge = "1111111111111111";
        using var session = AefEvalWriter.Start(_out, Options(capture), Start);
        session.AddTraces(Recording(Trace, Span));
        session.AddTraces(Recording(Trace, judge));
        session.AddWithTrace(Result(true), "c1", new(Trace, Span));
        session.AddMetrics("c1", [AgentEval.Core.MetricResult.Pass("llm_quality", 90)],
            new Dictionary<string, AefTraceLink> { ["llm_quality"] = new(Trace, judge) });
        var (directory, _) = session.Complete(Start.AddSeconds(2));
        var lines = AefTestRuns.Results(directory);
        var metric = Assert.Single(lines, l => (string?)l["path"] == "case/metrics/llm_quality");
        Assert.Equal(Trace, (string?)metric["traceLink"]?["traceId"]);
        Assert.Equal(judge, (string?)metric["traceLink"]?["spanId"]);
        var root = Assert.Single(lines, l => (string?)l["path"] == "case");
        Assert.Equal(Span, (string?)root["traceLink"]?["spanId"]);
        Assert.Equal("passed", (string?)root["state"]);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
        if (AefTestRuns.ReferenceVerify(directory) is { } reference) Assert.Equal("intact", (string?)reference["outcome"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddMetrics_UnknownKeyOrNullLink_RefusesBeforeAppendingAnyMetric(bool nullLink)
    {
        using var session = AefEvalWriter.Start(_out, Options(false), Start);
        session.AddWithTrace(Result(true), "c1", new(Trace, Span));
        Assert.Throws<ArgumentException>(() => session.AddMetrics("c1", [AgentEval.Core.MetricResult.Pass("code_quality", 90)],
            new Dictionary<string, AefTraceLink> { [nullLink ? "code_quality" : "wrong-key"] = nullLink ? null! : new(Trace, Span) }));
        session.AddMetrics("c1", [AgentEval.Core.MetricResult.Pass("code_quality", 90)]);
        var (directory, _) = session.Complete(Start.AddSeconds(1));
        var metric = Assert.Single(AefTestRuns.Results(directory), l => (string?)l["path"] == "case/metrics/code_quality");
        Assert.Null(metric["traceLink"]); // Existing overload never guesses the case's link.
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
    }

    [Fact]
    public void AddMetrics_UnrecordedJudgeSpan_RefusesCompletionRatherThanSealingAnIncorrectLink()
    {
        using var session = AefEvalWriter.Start(_out, Options(false), Start);
        session.AddTraces(Recording(Trace, Span));
        session.AddWithTrace(Result(true), "c1", new(Trace, Span));
        session.AddMetrics("c1", [AgentEval.Core.MetricResult.Pass("llm_quality", 90)],
            new Dictionary<string, AefTraceLink> { ["llm_quality"] = new(Trace, "1111111111111111") });
        Assert.Throws<AefInputException>(() => session.Complete(Start.AddSeconds(1)));
        Assert.False(File.Exists(Path.Combine(session.Directory, "seal.json")));
    }

    private static AefEvalRunOptions Options(bool capture) => new()
    {
        SubjectRef = "agent:recorded-tools", SubjectVersion = "test-v1", SubjectKind = AefSubjectKind.Agent,
        DatasetName = "controlled", DatasetBytes = Encoding.UTF8.GetBytes("[]"), TargetMode = AefTargetMode.Mocked,
        ContentCapture = capture ? AefContentCapture.On : AefContentCapture.Off,
    };

    private static JsonObject Recording(string trace, string span) => JsonNode.Parse($$"""
        {"resourceSpans":[{"scopeSpans":[{"scope":{"name":"controlled-test"},"spans":[{
          "traceId":"{{trace}}","spanId":"{{span}}","name":"observed test execution",
          "startTimeUnixNano":"1795608000000000000","endTimeUnixNano":"1795608001000000000"
        }]}]}]}
        """)!.AsObject();
}

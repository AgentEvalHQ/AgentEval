// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Collections;
using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Models;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Integrity;
using AgentEval.Results.ToolSequences;
using AgentEval.Results.Writing;

namespace AgentEval.Results.Adapters.Tests.Native;

public sealed class AefNativeToolSequenceTests : IDisposable
{
    private readonly string _out = AefTestRuns.TempPath("native-tool-sequence");
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
    public void Dispose() => AefTestRuns.Delete(_out);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Session_ExplicitSequence_CapturePolicyControlsDocumentAndMarker(bool capture)
    {
        var report = Report(); var profile = AefNativeToolSequence.Capture(["read", "read"], report);
        using var session = AefEvalWriter.Start(_out, Options(capture), Start);
        session.Add(new() { TestName = "case", Passed = true, Score = 100, ActualOutput = "done", ToolUsage = report }, "case", content: new()
        { ToolSequence = profile, Document = "another captured document", Input = "go" });
        var (directory, _) = session.Complete(Start.AddSeconds(1)); var result = Assert.Single(AefTestRuns.Results(directory));
        if (capture)
        {
            var marker = Assert.IsType<JsonObject>(result["ext"]?[AefToolSequenceCodec.Extension]); var id = (string)marker["evidenceId"]!;
            Assert.Equal(id, (string?)result["evidence"]![0]);
            var evidence = File.ReadAllLines(Path.Combine(directory, "evidence.ndjson")).Select(line => JsonNode.Parse(line)!).ToArray();
            Assert.Equal(evidence.Length, evidence.Select(e => (string)e["evidenceId"]!).Distinct().Count());
            var item = evidence.Single(e => (string?)e["evidenceId"] == id); var hash = ((string)item["link"]!["blob"]!)[7..];
            var document = AefToolSequenceCodec.Read(File.ReadAllBytes(Path.Combine(directory, "blobs", "sha256", hash[..2], hash)));
            Assert.Equal(new[] { "first", "second" }, document.Observed!.Select(c => c.CallId));
        }
        else { Assert.Null(result["ext"]?[AefToolSequenceCodec.Extension]); Assert.False(File.Exists(Path.Combine(directory, "evidence.ndjson"))); }
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
    }

    [Fact]
    public void Session_ContentOff_DoesNotEnumeratePoisonSequenceOrToolCalls()
    {
        using var session = AefEvalWriter.Start(_out, Options(false), Start);
        session.Add(new() { TestName = "case", Passed = true, Score = 100 }, "case", content: new()
        { ToolSequence = new("exact-order", new PoisonList(), null) });
        var (directory, _) = session.Complete(Start.AddSeconds(1));
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
    }

    [Fact]
    public void Capture_NullRecorderAndNullResult_RemainDifferentFromZeroCalls()
    {
        Assert.Null(AefNativeToolSequence.Capture([], null).Observed);
        Assert.Empty(AefNativeToolSequence.Capture([], new ToolUsageReport()).Observed!);
        var report = new ToolUsageReport(); report.AddCall(new() { CallId = "void", Name = "void", Order = 1, WasExecuted = true, Result = null });
        var call = Assert.Single(AefNativeToolSequence.Capture(["void"], report).Observed!);
        Assert.True(call.ResultObserved); Assert.Equal("null", call.ResultJson); Assert.False(call.ErrorReported);
    }

    [Fact]
    public void Attach_ContentOffWriter_DoesNotInspectAnyCapturedSequenceOrCalls()
    {
        var writer = AefRunWriter.Create(_out, new() { RunId = "content-off", Producer = new() { Name = "test", Version = "1" },
            Subject = new() { Ref = "agent:fixture", Kind = AefSubjectKind.Agent }, StartedAt = Start, ContentCapture = AefContentCapture.Off,
            Execution = new() { TargetMode = AefTargetMode.Mocked } });
        var line = new AefResult { CaseId = "case", Path = "case", Evaluator = new("code:fixture"), State = AefState.Passed };
        var attached = AefNativeContent.Attach(writer, line, new() { ToolSequence = new("exact-order", new PoisonList(), null), ToolCalls = new PoisonList() });
        Assert.Same(line, attached); Assert.Null(attached.Ext); Assert.Null(attached.Evidence);
        writer.AddResult(attached); writer.Close(AefRunStatus.Completed, Start.AddSeconds(1)); AefSealer.Seal(_out);
        Assert.False(File.Exists(Path.Combine(_out, "evidence.ndjson"))); Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(_out).Outcome);
    }

    private static ToolUsageReport Report()
    {
        var result = new ToolUsageReport();
        result.AddCall(new() { Name = "read", CallId = "first", Order = 1, WasExecuted = true, Arguments = new Dictionary<string, object?>(), Result = "retryable" });
        result.AddCall(new() { Name = "read", CallId = "second", Order = 2, WasExecuted = true, Result = 21 }); return result;
    }
    private static AefEvalRunOptions Options(bool capture) => new()
    { SubjectRef = "agent:fixture", DatasetName = "fixture", DatasetBytes = Encoding.UTF8.GetBytes("[]"), TargetMode = AefTargetMode.Mocked, ContentCapture = capture ? AefContentCapture.On : AefContentCapture.Off };
    private sealed class PoisonList : IReadOnlyList<string>
    {
        public int Count => throw new InvalidOperationException("Content-off must not inspect expectations.");
        public string this[int index] => throw new InvalidOperationException();
        public IEnumerator<string> GetEnumerator() => throw new InvalidOperationException();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

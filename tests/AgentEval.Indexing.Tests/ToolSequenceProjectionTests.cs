// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Results;
using AgentEval.Results.Integrity;
using AgentEval.Results.ToolSequences;
using AgentEval.Results.Writing;

namespace AgentEval.Indexing.Tests;

public sealed class ToolSequenceProjectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ae-tool-sequence-" + Guid.NewGuid().ToString("N"));
    private const string Evidence = "E-tool-sequence";
    private static AefToolSequenceCall[] Calls(params string[] names) => names.Select((name, i) => new AefToolSequenceCall("call-" + i, name, i + 1, true, false)).ToArray();
    private static JsonObject Result() => new() { ["evidence"] = new JsonArray(Evidence), ["ext"] = new JsonObject
        { [AefToolSequenceCodec.Extension] = new JsonObject { ["version"] = 1, ["evidenceId"] = Evidence } } };
    private static VerifiedEvidenceContent Content(AefToolSequenceDocument document) => new(Evidence, "document", "available",
        Encoding.UTF8.GetString(AefToolSequenceCodec.Write(document)), "sha256:" + new string('a', 64), null);
    private static VerifiedToolSequence Project(AefToolSequenceDocument document) => ToolSequenceProjection.Read(Result(), [Content(document)], default)!;

    [Theory]
    [InlineData("exact-order")]
    [InlineData("ordered-subsequence")]
    public void Read_MissingExtraAndRepeatedOccurrences_AlignsWithoutChangingPolicy(string match)
    {
        var value = Project(new(match, ["read", "read", "double"], Calls("read", "double", "audit")));
        Assert.Equal("available", value.Availability); Assert.Equal(new(2, 1, 1), value.Counts);
        Assert.Equal(new[] { "matched", "missing", "matched", "extra" }, value.Rows.Select(r => r.Kind));
        Assert.Equal(1, value.Rows[1].ExpectedIndex); Assert.Equal("call-1", value.Document!.Observed![value.Rows[2].ObservedIndex!.Value].CallId);
        Assert.Equal(match, value.Document.Match);
    }

    [Fact]
    public void Read_ReorderedNames_UsesDeterministicMissingThenMatchedThenExtraRows()
    {
        var value = Project(new("exact-order", ["a", "b"], Calls("b", "a")));
        Assert.Equal(new[] { "missing", "matched", "extra" }, value.Rows.Select(r => r.Kind));
        Assert.Equal(new(1, 1, 1), value.Counts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_EmptyExpectedAndUnknownOrRecordedZero_PreservesAbsence(bool recorded)
    {
        var value = Project(new("exact-order", [], recorded ? [] : null));
        Assert.Equal(recorded ? "available" : "not-recorded", value.Availability);
        if (recorded) Assert.Equal(new(0, 0, 0), value.Counts); else Assert.Null(value.Counts);
        Assert.Empty(value.Rows);
    }

    [Fact]
    public void Read_PartialCapture_DoesNotClaimMissingOrZeroCalls()
    {
        var value = Project(new("exact-order", ["write"], [], OmittedObservedCalls: 1));
        Assert.Equal("incomplete", value.Availability); Assert.Empty(value.Rows); Assert.Null(value.Counts); Assert.Equal(1, value.Document!.OmittedObservedCalls);
    }

    [Fact]
    public void Read_RequestedCallWithoutResult_NameMatchIsNotAnExecutionOrVerdict()
    {
        var call = new AefToolSequenceCall("pending", "write", 1, false, false, ApprovalState: "pending");
        var value = Project(new("exact-order", ["write"], [call]));
        Assert.Equal(1, value.Counts!.Matched); Assert.False(value.Document!.Observed![0].ResultObserved); Assert.Null(value.Document.Observed[0].ResultJson);
    }

    [Theory]
    [InlineData("withheld")]
    [InlineData("external")]
    [InlineData("too-large")]
    [InlineData("not-text")]
    public void Read_UnavailableExactContent_DoesNotUseAnotherDocument(string status)
    {
        var valid = Content(new("exact-order", ["read"], Calls("read")));
        var value = ToolSequenceProjection.Read(Result(), [valid with { Status = status, Text = null }, valid with { EvidenceId = "another" }], default)!;
        Assert.Equal(status, value.Availability); Assert.Null(value.Document); Assert.Empty(value.Rows); Assert.Null(value.Counts);
    }

    [Fact]
    public void Read_ExactCitationAbsentOrPreviewOmitted_RefusesFallback()
    {
        var content = Content(new("exact-order", ["read"], Calls("read")));
        var result = Result(); result["evidence"] = new JsonArray("another");
        Assert.Equal("not-cited", ToolSequenceProjection.Read(result, [content], default)!.Availability);
        Assert.Equal("preview-omitted", ToolSequenceProjection.Read(Result(), [content with { EvidenceId = "another" }], default)!.Availability);
    }

    [Theory]
    [InlineData("invalid-json")]
    [InlineData("duplicate-member")]
    [InlineData("invalid-kind")]
    [InlineData("invalid-marker")]
    [InlineData("unknown-version")]
    public void Read_InvalidOrUnsupportedDeclaration_YieldsTypedUnavailableInsteadOfInventedAlignment(string kind)
    {
        var content = Content(new("exact-order", ["read"], Calls("read"))); var result = Result();
        switch (kind)
        {
            case "invalid-json": content = content with { Text = "{" }; break;
            case "duplicate-member": content = content with { Text = "{\"version\":1,\"version\":2}" }; break;
            case "invalid-kind": content = content with { Kind = "output" }; break;
            case "invalid-marker": result["ext"]![AefToolSequenceCodec.Extension] = "wrong"; break;
            case "unknown-version": result["ext"]![AefToolSequenceCodec.Extension]!["version"] = 2; break;
        }
        var value = ToolSequenceProjection.Read(result, [content], default)!;
        Assert.Equal(kind == "unknown-version" ? "unsupported-version" : kind == "invalid-kind" ? "invalid-kind" : "invalid", value.Availability);
        Assert.Null(value.Document); Assert.Empty(value.Rows);
    }

    [Fact]
    public void Read_MaximumDistinctSequences_ProducesAll512RowsAndHonorsCancellation()
    {
        var value = Project(new("exact-order", Enumerable.Repeat("a", 256).ToArray(), Calls(Enumerable.Repeat("b", 256).ToArray())));
        Assert.Equal(512, value.Rows.Count); Assert.Equal(new(0, 256, 256), value.Counts);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => ToolSequenceProjection.Read(Result(), [], cancellation.Token));
    }

    [Fact]
    public void Read_SealedResultAndTamperedSource_UsesVerifiedExactSnapshot()
    {
        var start = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
        var writer = AefRunWriter.Create(_root, new()
        {
            RunId = "tool-sequence-fixture", Producer = new() { Name = "test", Version = "1" }, Subject = new() { Ref = "agent:fixture", Kind = AefSubjectKind.Agent },
            StartedAt = start, ContentCapture = AefContentCapture.On, Execution = new() { TargetMode = AefTargetMode.Mocked },
        });
        var document = new AefToolSequenceDocument("exact-order", ["read", "double"], Calls("read"));
        var line = writer.AttachContent(new() { CaseId = "one", Path = "sequence", Evaluator = new("fixture"), State = AefState.Failed },
            [new(AefEvidenceKind.Document, Encoding.UTF8.GetString(AefToolSequenceCodec.Write(document)))]);
        line = line with { Ext = new JsonObject { [AefToolSequenceCodec.Extension] = new JsonObject { ["version"] = 1, ["evidenceId"] = line.Evidence![0] } } };
        var handle = writer.AddResult(line); writer.Close(AefRunStatus.Completed, start.AddSeconds(1)); var seal = AefSealer.Seal(_root);
        var hash = AefRunVerifier.Verify(_root).RunHash!.Value.Value;
        var detail = new AefResultDetailReader().Read(_root, hash, handle.ResultId, start.AddMinutes(1))!;
        Assert.Equal("failed", detail.SealedState); Assert.Equal(new(1, 1, 0), detail.ToolSequence!.Counts);
        Assert.Equal(line.Evidence![0], detail.ToolSequence.EvidenceId); Assert.Equal(detail.Content[0].Digest, detail.ToolSequence.Digest);
        File.AppendAllText(Path.Combine(_root, "results.ndjson"), " ");
        Assert.Throws<EvidenceIndexException>(() => new AefResultDetailReader().Read(_root, hash, handle.ResultId, start.AddMinutes(1)));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}

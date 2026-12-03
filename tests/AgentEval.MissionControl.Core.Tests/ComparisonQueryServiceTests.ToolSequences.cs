// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.ToolSequences;
using AgentEval.Results.Signatures;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;
using AgentEval.Models;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResultToolSequence_ExactQueryAndRedaction_UsesSameVerifiedResultContent(bool redact)
    {
        var directory = Path.Combine(Root.Directory, "tool-sequence");
        var observed = new ToolUsageReport(); observed.AddCall(new() { Name = "read", CallId = "first", Order = 1, WasExecuted = true, Result = 21 });
        using var session = AefEvalWriter.Start(directory, new() { SubjectRef = "agent:synthetic", DatasetName = "fixture", DatasetBytes = "[]"u8.ToArray(),
            TargetMode = AefTargetMode.Mocked, ContentCapture = AefContentCapture.On }, Start);
        session.Add(new() { TestName = "case", Passed = false, Score = 0, ToolUsage = observed }, "case", content: new() { ToolSequence = AefNativeToolSequence.Capture(["read", "double"], observed) });
        directory = session.Complete(Start.AddSeconds(1)).Directory; session.Dispose();
        var id = _index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId, Path.GetRelativePath(Root.Directory, directory).Replace('\\', '/'), directory)).SourceId;
        var result = new SqliteEvidenceDetailReader(Options).ReadResults(new(id)).Items.Single();
        var service = new ResultDetailQueryService(new SqliteEvidenceSourceLookup(Options), new AefResultDetailReader(), [Root]);
        var detail = service.Result(id, result.ResultId, ViewAt).Data!;
        Assert.Equal("failed", detail.Result.SealedState); Assert.Equal(new(1, 1, 0), detail.Result.ToolSequence!.Counts);
        var before = QueryReportJson.Encode(detail); Assert.Equal("available", (string?)before["result"]?["toolSequence"]?["availability"]);
        Assert.DoesNotContain(directory, before.ToJsonString());
        if (redact)
        {
            var digest = detail.Result.ToolSequence.Digest![7..]; using var signer = EcdsaP256Signer.Generate();
            var overlay = AefOverlayWriter.Open(directory); overlay.Append(new() { Kind = AefOverlayKind.Redact, Target = new() { Blob = digest },
                By = new("reviewer:privacy", AefAssurance.Signed), At = ViewAt, Reason = "synthetic privacy test" }); overlay.SealBatch(signer);
            var policy = new TrustPolicy([new TrustedKey("reviewer:privacy", signer.PublicKey, [TrustPolicy.Redact])]);
            service = new(new SqliteEvidenceSourceLookup(Options), new AefResultDetailReader(), [Root], policy);
            var withheld = service.Result(id, result.ResultId, ViewAt).Data!.Result.ToolSequence!;
            Assert.Equal("withheld", withheld.Availability); Assert.Null(withheld.Document); Assert.Null(withheld.Counts); Assert.Empty(withheld.Rows);
        }
        else
        {
            File.AppendAllText(Path.Combine(directory, "results.ndjson"), " ");
            var changed = service.Result(id, result.ResultId, ViewAt); Assert.Equal(QueryState.Unavailable, changed.State); Assert.Null(changed.Data);
        }
    }
}

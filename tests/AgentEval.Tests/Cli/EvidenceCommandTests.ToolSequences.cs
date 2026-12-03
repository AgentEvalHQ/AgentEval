// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using AgentEval.Cli;
using AgentEval.Indexing;
using AgentEval.MissionControl.Core;
using AgentEval.Models;
using AgentEval.Results;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Suites;
using AgentEval.Results.ToolSequences;
using AgentEval.Results.Writing;
using System.Text.Json.Nodes;

namespace AgentEval.Tests.Cli;

public sealed partial class EvidenceCommandTests
{
    [Fact]
    public void Query_ResultToolSequence_MatchesCoreAndRefusesChangedExactData()
    {
        var directory = Path.Combine(Root.Directory, "synthetic-tools"); var started = DateTimeOffset.Parse(At, System.Globalization.CultureInfo.InvariantCulture).AddMinutes(-1);
        var observed = new ToolUsageReport(); observed.AddCall(new() { Name = "read", CallId = "call-one", Order = 1, WasExecuted = true, Result = "retryable" });
        using var session = AefEvalWriter.Start(directory, new() { SubjectRef = "agent:synthetic", DatasetName = "fixture", DatasetBytes = "[]"u8.ToArray(),
            TargetMode = AefTargetMode.Mocked, ContentCapture = AefContentCapture.On }, started);
        session.Add(new() { TestName = "case", Passed = false, Score = 0, ToolUsage = observed }, "case", content: new() { ToolSequence = AefNativeToolSequence.Capture(["read", "read"], observed) });
        directory = session.Complete(started.AddSeconds(1)).Directory; session.Dispose();
        using var index = new SqliteEvidenceIndexWriter(new() { DatabasePath = Database }, new SqliteEvidenceIndexSchema()); index.BindRoots([Root]);
        var id = index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId, Path.GetRelativePath(Root.Directory, directory).Replace('\\', '/'), directory)).SourceId;
        var row = new SqliteEvidenceDetailReader(new() { DatabasePath = Database }).ReadResults(new(id)).Items.Single();
        var expected = new ResultDetailQueryService(new SqliteEvidenceSourceLookup(new() { DatabasePath = Database }), new AefResultDetailReader(), [Root]).Result(id, row.ResultId, AefTime.Parse(At)).Data!;
        var actual = Run(Request("result", id) with { ResultId = row.ResultId, At = At, ExpectedInstance = expected.IndexInstanceId,
            ExpectedGeneration = expected.IndexGeneration, ExpectedData = QueryReportJson.Digest(expected) });
        Assert.Equal(ExitCodes.Success, actual.Exit); Assert.True(JsonNode.DeepEquals(QueryReportJson.Encode(expected), actual.Json["data"]));
        Assert.Equal(1, (int)actual.Json["data"]!["result"]!["toolSequence"]!["counts"]!["missing"]!);
        Assert.Equal("failed", (string?)actual.Json["data"]!["result"]!["sealedState"]);
        var stale = Run(Request("result", id) with { ResultId = row.ResultId, At = At, ExpectedData = new string('e', 64) });
        Assert.Null(stale.Json["data"]); Assert.NotEqual(ExitCodes.Success, stale.Exit);
    }
}

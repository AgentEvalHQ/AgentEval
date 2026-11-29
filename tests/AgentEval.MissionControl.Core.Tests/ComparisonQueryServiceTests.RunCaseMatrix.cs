// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Indexing;
using AgentEval.Results.Suites;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    [Fact]
    public void RunCaseMatrix_ExactFrozenRoster_PagesRowsAndSeparatesIncompatibleRuns()
    {
        var baseline = Write("matrix-baseline", ids: ["alpha", "beta"]);
        var candidate = Write("matrix-candidate", passed: true, ids: ["alpha", "beta"], missingCase: "beta");
        var different = Write("matrix-other", passed: true, ids: ["alpha", "gamma"]);
        var lookup = new SqliteEvidenceSourceLookup(Options);
        var expected = lookup.Find(baseline.Id)!;
        var service = Matrix(lookup);
        var request = new RunCaseMatrixRequest(baseline.Id, expected.InstanceId, expected.Generation,
            [baseline.Id, candidate.Id, different.Id], ViewAt, PageSize: 1);

        var first = Assert.IsType<RunCaseMatrixPage>(service.Read(request).Data);
        var second = Assert.IsType<RunCaseMatrixPage>(service.Read(request with { Offset = 1 }).Data);
        Assert.Equal(2, first.Total);
        Assert.Equal(first.Columns, second.Columns);
        var alpha = Assert.Single(first.Rows);
        var beta = Assert.Single(second.Rows);
        Assert.Equal("alpha", alpha.CaseId);
        Assert.Equal("beta", beta.CaseId);
        Assert.Equal("failed", alpha.Cells[0].SealedState);
        Assert.Equal("passed", alpha.Cells[1].EffectiveState);
        Assert.Equal("not_measured", beta.Cells[1].SealedState);
        Assert.Equal(RunCaseMatrixCellState.IncompatibleSuite, alpha.Cells[2].State);
        Assert.Null(alpha.Cells[2].ResultId);
        Assert.Equal("definition-mismatch", first.Columns[2].SuiteCompatibility);
        Assert.Null(first.Columns[2].RecordedCases);
        Assert.Equal(1, first.Columns[1].EffectivePassedCases);
        var original = new LineageQueryService(lookup, new AefLineageReader(), [Root])
            .Read(new(candidate.Id, ViewAt, first.Columns[1].Run)).Data!;
        Assert.Equal(Assert.Single(original.Graph.Results, row => row.CaseId == "alpha").ResultId, alpha.Cells[1].ResultId);
        Assert.Equal(original.Graph.SnapshotDigest, first.Columns[1].SnapshotDigest);
        Assert.DoesNotContain(candidate.Directory, QueryReportJson.Encode(first).ToJsonString());
    }

    [Fact]
    public void RunCaseMatrix_ChangedIndexAndInvalidWindow_DoesNotReturnAPartialMatrix()
    {
        var original = Write("matrix-original", ids: ["alpha", "beta"]);
        var lookup = new SqliteEvidenceSourceLookup(Options);
        var indexed = lookup.Find(original.Id)!;
        var service = Matrix(lookup);
        var requested = new RunCaseMatrixRequest(original.Id, indexed.InstanceId, indexed.Generation, [original.Id], ViewAt);
        Assert.Equal(QueryState.Available, service.Read(requested).State);
        Assert.Equal(QueryState.InvalidRequest, service.Read(requested with { SourceIds = [original.Id, original.Id] }).State);
        Assert.Equal(QueryState.InvalidRequest, service.Read(requested with { PageSize = 101 }).State);
        Assert.Throws<OperationCanceledException>(() => service.Read(requested, new(true)));

        Write("matrix-index-change", ids: ["alpha", "beta"]);
        var refused = service.Read(requested);
        Assert.Equal("selection-changed", refused.Code);
        Assert.Equal(QueryState.StaleCursor, refused.State);
        Assert.Null(refused.Data);
    }

    private RunCaseMatrixQueryService Matrix(SqliteEvidenceSourceLookup lookup)
    {
        var compatibility = new SuiteCompatibilityEvaluator();
        return new(lookup, new SuiteQueryService(lookup, new SuiteIdentityReader(), compatibility, [Root]),
            new LineageQueryService(lookup, new AefLineageReader(), [Root]), compatibility);
    }
}

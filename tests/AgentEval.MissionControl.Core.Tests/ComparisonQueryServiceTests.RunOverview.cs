// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Adapters.Reading;
using AgentEval.Results.Integrity;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    [Fact]
    public void RunOverview_SealedMeasuredSummary_PreservesCensusIntervalUsageAndExactTiming()
    {
        var folder = Path.Combine(Root.Directory, "measured");
        var start = AefTime.Parse("2026-11-01T12:00:00.000000009Z");
        var end = AefTime.Parse("2026-11-01T12:00:01.000000010Z");
        var writer = AefRunWriter.Create(folder, new()
        {
            RunId = "measured", Producer = new() { Name = "local-calculation", Version = "1" },
            Subject = new() { Ref = "workflow:local-calculation", Kind = AefSubjectKind.Workflow, Version = "local:v1", Environment = "development" },
            Suite = new() { Ref = "dataset:local-calculation", Version = "v1" }, StartedAt = start,
            ContentCapture = AefContentCapture.Off, Execution = new() { TargetMode = AefTargetMode.Live },
        });
        writer.SetMetrics([new() { Id = "total", Kind = AefMetricKind.Score, Direction = AefMetricDirection.HigherBetter, Scale = AefScale.Between(0, 100), Unit = "points" }]);
        var computed = new[] { 17, 4 }.Sum();
        writer.AddResult(new() { Lane = "arithmetic", CaseId = "sum", Path = "sum", Evaluator = new("code:sum"),
            State = AefState.Passed, Scores = [new() { Metric = "total", Value = computed }] });
        writer.SetSummary(new()
        {
            Lanes = [new("arithmetic", [new() { Metric = "total", Path = "sum", Rule = "sum at least 20",
                Decide = _ => new(AefSummaryVerdict.Passed, Stderr: 0, Ci: new(21, 21, 0.95, "exact")) }])],
            Usage = [new() { Role = AefUsageRole.Agent, InputTokens = 0, CostUsd = 0, CostSource = "measured" },
                new() { Role = AefUsageRole.Judge, Model = "local-rule", OutputTokens = 0 }],
        });
        writer.Close(AefRunStatus.Completed, end);
        AefSealer.Seal(folder);
        var id = _index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId, "measured", folder)).SourceId;
        var binding = Lineage().Read(new(id, ViewAt)).Data!.Binding;
        var report = Assert.IsType<SelectedRunOverview>(Overview().Read(id, binding).Data);

        Assert.Equal(id, report.SourceId);
        Assert.Equal(binding, report.Binding);
        var overview = report.Overview;
        Assert.Equal(binding.RunHash, overview.RunHash);
        Assert.Equal("development", overview.Identity.Environment);
        Assert.Equal("local:v1", overview.Identity.SubjectVersion);
        Assert.Equal("v1", overview.Identity.SuiteVersion);
        Assert.Equal(start.ToString(), overview.StartedAt);
        Assert.Equal(end.ToString(), overview.EndedAt);
        Assert.Equal(1.000000001m, overview.DurationSeconds);
        Assert.Null(overview.TotalCostUsd);
        Assert.Empty(overview.Judges);
        Assert.Equal(0, overview.Usage[0].CostUsd);
        Assert.Equal(0, overview.Usage[0].InputTokens);
        Assert.Null(overview.Usage[0].OutputTokens);
        Assert.Null(overview.Usage[1].CostUsd);
        Assert.Equal("judge", overview.Usage[1].Role);
        var measure = Assert.Single(overview.Measurements);
        Assert.Equal((1L, 1L, 0L), (measure.Measured, measure.Total, measure.NotMeasured));
        Assert.Equal(21, measure.Value);
        Assert.Equal("sum at least 20", measure.Rule);
        Assert.Equal(0, measure.StandardError);
        Assert.Equal(new AefRunOverviewInterval(21, 21, 0.95, "exact"), measure.Interval);
        Assert.DoesNotContain(_temporary, QueryReportJson.Encode(report).ToJsonString());
    }

    [Fact]
    public void RunOverview_SealedJudgeDeclarations_PreservesOrderAndOptionalFacts()
    {
        var folder = Path.Combine(Root.Directory, "declared-judges");
        var start = AefTime.Parse("2026-11-01T12:00:00Z");
        var end = AefTime.Parse("2026-11-01T12:00:01Z");
        var firstRubric = "sha256:" + new string('a', 64);
        var secondRubric = "sha256:" + new string('b', 64);
        var writer = AefRunWriter.Create(folder, new()
        {
            RunId = "declared-judges", Producer = new() { Name = "judge-declaration-test", Version = "1" },
            Subject = new() { Ref = "workflow:judge-declarations", Kind = AefSubjectKind.Workflow, Version = "v1" },
            StartedAt = start, ContentCapture = AefContentCapture.Off, Execution = new() { TargetMode = AefTargetMode.Mocked },
            Judges =
            [
                new() { Model = "panel-model", Provider = "test-provider", Mode = AefJudgeMode.Panel, PanelSize = 2, RubricDigest = firstRubric },
                new() { Model = "panel-model", Provider = "test-provider", Mode = AefJudgeMode.Panel, PanelSize = 2, RubricDigest = secondRubric },
                new() { Model = "shadow-model", Mode = AefJudgeMode.Shadow },
                new() { Model = "model-without-optional-facts" },
            ],
        });
        writer.AddResult(new() { CaseId = "case", Path = "case", Evaluator = new("code:fixture"), State = AefState.Passed });
        writer.Close(AefRunStatus.Completed, end);
        AefSealer.Seal(folder);
        var id = _index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId, "declared-judges", folder)).SourceId;
        var binding = Lineage().Read(new(id, ViewAt)).Data!.Binding;
        var overview = Assert.IsType<SelectedRunOverview>(Overview().Read(id, binding).Data).Overview;

        Assert.Equal(binding.RunHash, overview.RunHash);
        Assert.Equal(
            [
                new AefRunOverviewJudge("panel-model", "test-provider", "panel", 2, firstRubric),
                new AefRunOverviewJudge("panel-model", "test-provider", "panel", 2, secondRubric),
                new AefRunOverviewJudge("shadow-model", null, "shadow", null, null),
                new AefRunOverviewJudge("model-without-optional-facts", null, null, null, null),
            ],
            overview.Judges);
    }

    [Fact]
    public void RunOverview_StaleBindingAndModifiedBytes_RefuseWithoutAReplacementRun()
    {
        var run = Write("overview");
        var binding = Lineage().Read(new(run.Id, ViewAt)).Data!.Binding;
        var service = Overview();
        Assert.Equal(QueryState.StaleCursor, service.Read(run.Id, binding with { IndexGeneration = binding.IndexGeneration + 1 }).State);
        Assert.Equal(QueryState.InvalidRequest, service.Read("invalid", binding).State);
        Assert.Throws<OperationCanceledException>(() => service.Read(run.Id, binding, new(true)));
        File.AppendAllText(Path.Combine(run.Directory, "summary.json"), "\n");
        var modified = service.Read(run.Id, binding);
        Assert.Equal(QueryState.Unavailable, modified.State);
        Assert.Null(modified.Data);
    }

    private RunOverviewQueryService Overview() => new(new SqliteEvidenceSourceLookup(Options), new AefRunOverviewReader(), [Root]);
}

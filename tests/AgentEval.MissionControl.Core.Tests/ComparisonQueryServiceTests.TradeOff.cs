// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Models;
using AgentEval.Output;
using AgentEval.Results.Adapters.Comparison;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    [Fact]
    public void Compare_TradeOffOptIn_ProjectsOnlySealedOperationsAndKeepsScoreDigest()
    {
        var baseline = Write("operational-base", performance: _ => Recording(140, 0m));
        var candidate = Write("operational-next", true, performance: _ => Recording(225, .002m));
        var service = Service();
        var request = new ComparisonQueryRequest(baseline.Id, candidate.Id);
        var original = service.Compare(request).Data!;
        var bound = request with { Expected = original.Binding, IncludeTradeOff = true };
        var report = service.Compare(bound).Data!;
        Assert.Equal(ComparisonVerdict.Comparable, report.Verdict);
        Assert.False(QueryReportJson.Encode(original).AsObject().ContainsKey("tradeOff"));
        Assert.Equal(QueryReportJson.Digest(original), QueryReportJson.Digest(report with { TradeOff = null }));
        var operations = Assert.Single(report.TradeOff!);
        Assert.Equal("case", operations.ScenarioId);
        Assert.Equal("selected-result", operations.Baseline!.Basis);
        Assert.Equal(new AefComparisonOperationalMeasure(0, 1, 1, "recorded"), operations.Baseline.AgentCostUsd);
        Assert.Equal(new AefComparisonOperationalMeasure(140, 1, 1, "recorded"), operations.Baseline.DurationMs);
        Assert.Equal(.002, operations.Candidate!.AgentCostUsd.Value);
        Assert.Equal(225, operations.Candidate.DurationMs.Value);
        File.AppendAllText(Path.Combine(candidate.Directory, "results.ndjson"), " ");
        Assert.Null(service.Compare(bound).Data);
    }

    [Fact]
    public void Compare_RepeatCoverage_IncompleteAxesGiveNoAvailableSubsetMean()
    {
        var baseline = Write("complete", trials: 3, performance: i => Recording(100 + 50 * i, .002m));
        var candidate = Write("missing-cost", true, trials: 3, performance: i => Recording(240 + 10 * i, i == 1 ? null : .001m));
        var service = Service();
        var report = service.Compare(new(baseline.Id, candidate.Id) { IncludeTradeOff = true }).Data!;
        var row = Assert.Single(report.TradeOff!);
        Assert.Equal("repeat-mean", row.Baseline!.Basis);
        Assert.Equal(new AefComparisonOperationalMeasure(150, 3, 3, "recorded"), row.Baseline.DurationMs);
        Assert.Equal(new AefComparisonOperationalMeasure(.002, 3, 3, "recorded"), row.Baseline.AgentCostUsd);
        Assert.Equal(new AefComparisonOperationalMeasure(250, 3, 3, "recorded"), row.Candidate!.DurationMs);
        Assert.Equal(new AefComparisonOperationalMeasure(null, 2, 3, "incomplete"), row.Candidate.AgentCostUsd);
        var aborted = Write("missing-repetition", trials: 2, plannedTrials: 3, performance: _ => Recording(120, .001m));
        var refused = service.Compare(new(baseline.Id, aborted.Id, Strict: true) { IncludeTradeOff = true }).Data!;
        Assert.Equal(ComparisonVerdict.Incomparable, refused.Verdict);
        Assert.Null(Assert.Single(refused.Cases).Delta);
        var absent = Assert.Single(refused.TradeOff!).Candidate!;
        Assert.Equal(new AefComparisonOperationalMeasure(null, 2, 3, "incomplete"), absent.DurationMs);
        Assert.Equal(new AefComparisonOperationalMeasure(null, 2, 3, "incomplete"), absent.AgentCostUsd);
    }

    private static PerformanceMetrics Recording(int milliseconds, decimal? cost) => new()
    {
        StartTime = Start, EndTime = Start.AddMilliseconds(milliseconds), ModelUsed = "controlled-unit",
        PromptTokens = 10, CompletionTokens = 1, EstimatedCost = cost,
    };
}

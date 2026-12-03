// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Output;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    [Fact]
    public void Compare_OptInSubset_SeparatesEligibleCasesAndEveryExcludedReason()
    {
        var baseline = Write("subset-baseline", ids: ["included", "blocked", "missing", "removed"], trials: 3);
        var candidate = Write("subset-candidate", true, ["included", "blocked", "missing", "added"], trials: 3,
            changedPolicyCase: "blocked", missingCase: "missing");
        var service = Service();
        var request = new ComparisonQueryRequest(baseline.Id, candidate.Id);
        var whole = service.Compare(request).Data!;
        Assert.Null(whole.ComparableSubset);
        Assert.False(QueryReportJson.Encode(whole).AsObject().ContainsKey("comparableSubset"));
        var report = service.Compare(request with { IncludeComparableSubset = true, Expected = whole.Binding }).Data!;
        Assert.Equal(ComparisonVerdict.Incomparable, report.Verdict);
        Assert.Null(report.Recovered);
        Assert.Null(report.Regressed);
        Assert.Empty(report.MatchedCaseInference);
        Assert.Equal(QueryReportJson.Digest(whole), QueryReportJson.Digest(report with { ComparableSubset = null }));
        Assert.All(report.Cases, item => Assert.Null(item.Delta));
        var subset = report.ComparableSubset!;
        Assert.Equal("comparable-subset", subset.State);
        var included = Assert.Single(subset.Included);
        Assert.Equal("included", included.ScenarioId);
        Assert.Equal(100d, included.Delta);
        Assert.NotNull(included.Uncertainty.ScoreDifference.Interval);
        var exclusions = subset.Excluded.ToDictionary(item => item.ScenarioId, item => Assert.Single(item.Reasons));
        Assert.Equal("baseline-case-absent", exclusions["added"]);
        Assert.Equal("candidate-case-absent", exclusions["removed"]);
        Assert.Equal("blocked-axes", exclusions["blocked"]);
        Assert.Equal("missing-score", exclusions["missing"]);
        Assert.Equal(report.Cases.Count, subset.Included.Count + subset.Excluded.Count);
    }

    [Fact]
    public void Compare_SubsetWithNoEligibleCases_KeepsRefusalAndStrictPolicy()
    {
        var baseline = Write("subset-strict-left", ids: ["case"]);
        var candidate = Write("subset-strict-right", true, ["case"]);
        var service = Service();
        var strict = service.Compare(new(baseline.Id, candidate.Id, Strict: true) { IncludeComparableSubset = true }).Data!;
        Assert.Equal("no-eligible-cases", strict.ComparableSubset!.State);
        Assert.Empty(strict.ComparableSubset.Included);
        Assert.Contains("strict-unpinned-axes", Assert.Single(strict.ComparableSubset.Excluded).Reasons);
        var whole = service.Compare(new(baseline.Id, candidate.Id) { IncludeComparableSubset = true }).Data!;
        Assert.Equal("whole-pair-comparable", whole.ComparableSubset!.State);
        Assert.Empty(whole.ComparableSubset.Included);

        var other = Write("subset-other", ids: ["other"]);
        var disjoint = service.Compare(new(baseline.Id, other.Id) { IncludeComparableSubset = true }).Data!;
        Assert.Equal("no-eligible-cases", disjoint.ComparableSubset!.State);
        Assert.Empty(disjoint.ComparableSubset.Included);
        Assert.Equal(2, disjoint.ComparableSubset.Excluded.Count);
    }

    [Fact]
    public void Compare_SubsetRequestAfterTampering_RefusesTheEntireReport()
    {
        var left = Write("subset-tamper-left", ids: ["both", "left"]);
        var right = Write("subset-tamper-right", true, ["both", "right"]);
        var service = Service();
        var request = new ComparisonQueryRequest(left.Id, right.Id) { IncludeComparableSubset = true };
        var verified = service.Compare(request).Data!;
        Assert.Single(verified.ComparableSubset!.Included);
        File.AppendAllText(Path.Combine(right.Directory, "results.ndjson"), "\n");
        Assert.Null(service.Compare(request with { Expected = verified.Binding }).Data);
    }
}

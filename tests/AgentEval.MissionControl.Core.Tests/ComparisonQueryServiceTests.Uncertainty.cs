// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using AgentEval.Comparison;
using AgentEval.Indexing;
using AgentEval.Results.Adapters.Comparison;
using AgentEval.Results.Integrity;
using AgentEval.Results.Runs;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    private string Rewrite((string Id, string Directory) run, Action<JsonObject> rootChange, Action<JsonObject>? metricChange = null,
        string selectedCase = "case")
    {
        var path = Path.Combine(run.Directory, "results.ndjson");
        var lines = File.ReadAllLines(path).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        rootChange(lines.Single(line => line["trial"] is null && line["parentResultId"] is null && (string?)line["caseId"] == selectedCase));
        File.WriteAllText(path, string.Join("\n", lines.Select(line => line.ToJsonString())) + "\n");
        if (metricChange is not null)
        {
            var file = Path.Combine(run.Directory, "metrics.json"); var metrics = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            metricChange(metrics); File.WriteAllText(file, metrics.ToJsonString());
        }
        // Keep this synthetic fixture's derived summary truthful before its new seal.
        var summaryPath = Path.Combine(run.Directory, "summary.json");
        var summary = JsonNode.Parse(File.ReadAllText(summaryPath))!.AsObject();
        var definitions = JsonNode.Parse(File.ReadAllText(Path.Combine(run.Directory, "metrics.json")))!["metrics"]!.AsArray()
            .ToDictionary(metric => (string)metric!["id"]!, metric => (string)metric!["kind"]!);
        var lanes = summary["lanes"]!.AsArray().Select(lane => (string)lane!["lane"]!).ToArray();
        foreach (var lane in summary["lanes"]!.AsArray()) foreach (var entry in lane!["metrics"]!.AsArray())
        {
            var metric = (string)entry!["metric"]!;
            var figures = AefSummaryCalculator.Compute(lines, lanes, (string)lane["lane"]!, metric, definitions[metric],
                (string)entry["path"]!, (string?)entry["aggregate"]?["method"]);
            entry["N"] = figures.N; entry["n"] = figures.Measured; entry["notMeasured"] = figures.NotMeasured;
            entry["sum"] = figures.Sum; entry["sumSq"] = figures.SumOfSquares; entry["value"] = figures.Value;
        }
        File.WriteAllText(summaryPath, summary.ToJsonString());
        File.Delete(Path.Combine(run.Directory, "seal.json")); AefSealer.Seal(run.Directory);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(run.Directory).Outcome);
        return _index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId,
            Path.GetRelativePath(Root.Directory, run.Directory).Replace('\\', '/'), run.Directory)).SourceId;
    }

    [Fact]
    public void Compare_SinglePointAndRepeatedPopulation_DoNotInventAFirstArmSample()
    {
        var a = Write("one"); var b = Write("repeated", true, trials: 3);
        var row = Service().Compare(new(a.Id, b.Id)).Data!.Cases.Single();
        Assert.Null(row.Baseline!.Uncertainty!.Census.Recorded);
        Assert.Equal(0, row.Baseline.Uncertainty.Census.Observed);
        Assert.Equal(3, row.Candidate!.Uncertainty!.Census.Observed);
        Assert.Null(row.Uncertainty!.ScoreDifference.Interval);
        Assert.Equal("pair-not-comparable", row.Uncertainty.ScoreDifference.NotEstablishedReason); // asymmetric aggregation is a refusal axis
    }

    [Fact]
    public void Compare_CompleteRecordedRepeats_ReturnsBothDenominatorsAndConditionalIntervalsWithoutRawTrialRows()
    {
        var a = Write("a", trials: 3); var b = Write("b", true, trials: 3);
        var report = Service().Compare(new(a.Id,b.Id)).Data!; var row = Assert.Single(report.Cases);
        var before = row.Baseline!.Uncertainty!; var after = row.Candidate!.Uncertainty!;
        Assert.Equal("results", before.Source); Assert.True(before.Census.Complete);
        Assert.Equal(3, before.Census.Recorded); Assert.Equal(3, before.Census.Planned); Assert.Equal(3, before.Census.NumericScores);
        Assert.Equal(3, before.Census.Failed); Assert.Equal(3, after.Census.Passed);
        Assert.Equal(0, before.ScoreMean.Value); Assert.Equal(100, after.ScoreMean.Value);
        Assert.Equal(.95, row.Uncertainty!.ScoreDifference.Interval!.Level);
        Assert.Equal(100, row.Uncertainty.ScoreDifference.Value);
        Assert.Equal(1, row.Uncertainty.PassRateDifference.Value);
        Assert.Equal(.95, row.Uncertainty.PassRateDifference.Interval!.Level);
        var json = QueryReportJson.Encode(report).ToJsonString();
        Assert.DoesNotContain("\"trial\":",json); Assert.DoesNotContain("\"trials\":[",json);
        Assert.Contains("not established",string.Join(" ",report.UncertaintyAssumptions));
    }

    [Fact]
    public void Compare_OneMissingTrial_PreservesItsCensusAndDoesNotAverageTheSurvivors()
    {
        var a = Write("partial", trials: 3, missingTrial: 1); var b = Write("complete", true, trials: 3);
        var row = Service().Compare(new(a.Id,b.Id)).Data!.Cases.Single(); var population = row.Baseline!.Uncertainty!;
        Assert.Equal(3,population.Census.Recorded); Assert.Equal(3,population.Census.Observed); Assert.Equal(2,population.Census.NumericScores);
        Assert.Equal(1,population.Census.States["not_measured"]);
        Assert.Null(population.ScoreMean.Value); Assert.Null(population.ScoreMean.Interval);
        Assert.Equal("trial-scores-incomplete",population.ScoreMean.NotEstablishedReason);
        Assert.Null(population.PassRate.Interval); Assert.Equal("non-decisive-trial-states",population.PassRate.NotEstablishedReason);
        Assert.Null(row.Uncertainty!.ScoreDifference.Value); Assert.Null(row.Uncertainty.ScoreDifference.Interval);
    }

    [Fact]
    public void Compare_AbortedPlannedPopulation_RetainsObservedCountsWithoutClaimingACompleteSamplingRun()
    {
        var a = Write("aborted",trials: 2,plannedTrials: 3); var b = Write("complete",true,trials: 3);
        var report = Service().Compare(new(a.Id,b.Id)).Data!; var population = report.Cases.Single().Baseline!.Uncertainty!;
        Assert.Equal("aborted",report.Baseline.Status); Assert.Equal(2,population.Census.Recorded); Assert.Equal(3,population.Census.Planned);
        Assert.False(population.Census.Complete); Assert.Equal("planned-trials-incomplete",population.ScoreMean.NotEstablishedReason);
        Assert.Null(population.PassRate.Interval);
    }

    [Fact]
    public void Compare_OlderRepeatsWithoutAggregation_KeepPointDeltasButWithholdMeanIntervals()
    {
        var a = Write("a",trials: 3); var b = Write("b",true,trials: 3);
        var aid = Rewrite(a,line => line["ext"]!["agenteval.comparison"]!.AsObject().Remove("trialScoreAggregation"));
        var bid = Rewrite(b,line => line["ext"]!["agenteval.comparison"]!.AsObject().Remove("trialScoreAggregation"));
        var report = Service().Compare(new(aid,bid)).Data!; var row = report.Cases.Single();
        Assert.Equal(100,row.Delta); Assert.Equal("not-established",report.Uncertainty);
        Assert.Null(row.Uncertainty!.ScoreDifference.Interval);
        Assert.Equal("baseline-score-aggregation-not-established",row.Uncertainty.ScoreDifference.NotEstablishedReason);
        Assert.NotNull(row.Uncertainty.PassRateDifference.Interval); // separately labelled decisive-state rate, never a score interval
        var strict = Service().Compare(new(aid,bid,Strict:true)).Data!.Cases.Single();
        Assert.Null(strict.Delta); Assert.Null(strict.Uncertainty!.PassRateDifference.Interval);
    }

    [Fact]
    public void Compare_ChangedAggregationOrBlockedOtherCase_WithholdsEveryDifferenceInterval()
    {
        var a=Write("a",trials:3);var b=Write("b",true,trials:3);
        var bid=Rewrite(b,line=>line["ext"]!["agenteval.comparison"]!["trialScoreAggregation"]="median");
        var refused=Service().Compare(new(a.Id,bid)).Data!;
        Assert.Equal("withheld-incomparable",refused.Uncertainty);
        Assert.All(refused.Cases,row=>{Assert.Null(row.Delta);Assert.Null(row.Uncertainty!.ScoreDifference.Value);Assert.Null(row.Uncertainty.ScoreDifference.Interval);Assert.Null(row.Uncertainty.PassRateDifference.Interval);});
        var c=Write("c",ids:["stable","changed"],trials:3);
        var d=Write("d",true,["stable","changed"],trials:3,changedPolicyCase:"changed");
        Assert.All(Service().Compare(new(c.Id,d.Id)).Data!.Cases,row=>Assert.Equal("pair-not-comparable",row.Uncertainty!.ScoreDifference.NotEstablishedReason));
    }

    [Fact]
    public void Compare_ProducerReportedInterval_RetainsItsOwnQuantityBindingWithoutAttachingItToTheDelta()
    {
        var a=Write("a");var b=Write("b",true);
        var aid=Rewrite(a,line=>line["uncertainty"]=new JsonObject{["ci"]=new JsonObject{["low"]=0,["high"]=25,["level"]=.9,["method"]="recorded-method"}});
        var row=Service().Compare(new(aid,b.Id)).Data!.Cases.Single();
        var reported=row.Baseline!.Uncertainty!.ReportedInterval!;
        Assert.Equal("recorded-method",reported.Method);Assert.Equal(.9,reported.Level);Assert.True(reported.SelectedMetricBound);
        Assert.Null(row.Uncertainty!.ScoreDifference.Interval);Assert.Equal(100,row.Delta);
    }

    [Fact]
    public void Compare_SelectedScoreContradictsTheRecordedMean_WithholdsTheMeanClaim()
    {
        var a=Write("a",trials:3);var b=Write("b",true,trials:3);
        var aid=Rewrite(a,line=>line["scores"]![0]!["value"]=25);
        var row=Service().Compare(new(aid,b.Id)).Data!.Cases.Single();
        Assert.Equal(75,row.Delta);Assert.Null(row.Uncertainty!.ScoreDifference.Interval);
        Assert.Equal("selected-score-differs-from-recorded-trial-mean",row.Baseline!.Uncertainty!.ScoreMean.NotEstablishedReason);
    }

    [Fact]
    public void Compare_TrialBudgetExceeded_RefusesBeforeCallingTheStatisticsService()
    {
        var a=Write("a",trials:3);var b=Write("b",true,trials:3);var calculator=new RejectingCalculator();
        var service=new ComparisonQueryService(new SqliteEvidenceSourceLookup(Options),Reader(),new SuiteCompatibilityEvaluator(),[Root],new(){MaxTrialObservations=5},calculator);
        var result=service.Compare(new(a.Id,b.Id));
        Assert.Equal(QueryState.ResourceLimit,result.State);Assert.Equal("comparison-trial-observation-limit",result.Code);Assert.Null(result.Data);
        Assert.Throws<ArgumentOutOfRangeException>(()=>Service(new(){MaxTrialObservations=20_001}));
    }

    private sealed class RejectingCalculator : IComparisonUncertaintyCalculator
    {
        public UncertaintyEstimate BoundedMean(IReadOnlyList<double> values,double? minimum,double? maximum)=>throw new InvalidOperationException("Statistics must not run after budget refusal.");
        public UncertaintyEstimate PassRate(int passed,int total)=>throw new InvalidOperationException("Statistics must not run after budget refusal.");
        public UncertaintyDifference BoundedMeanDifference(IReadOnlyList<double> baseline,IReadOnlyList<double> candidate,double? minimum,double? maximum)=>throw new InvalidOperationException("Statistics must not run after budget refusal.");
        public UncertaintyDifference PassRateDifference(int baselinePassed,int baselineTotal,int candidatePassed,int candidateTotal)=>throw new InvalidOperationException("Statistics must not run after budget refusal.");
    }
}

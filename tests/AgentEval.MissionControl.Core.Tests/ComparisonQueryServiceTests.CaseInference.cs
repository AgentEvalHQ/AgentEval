// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Output;
using System.Text.Json.Nodes;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    [Fact]
    public void Compare_RepeatedTrials_DoNotInflateTheMatchedCaseSignTestDenominator()
    {
        string[] ids=["a","b","c","d","e","f"];
        var a=Write("a",ids:ids,trials:3);var b=Write("b",true,ids,trials:3);
        var report=Service().Compare(new(a.Id,b.Id)).Data!;var group=Assert.Single(report.MatchedCaseInference);
        Assert.Equal(6,group.MatchedCases);Assert.Equal(6,group.MeasuredPairs);Assert.Equal(6,group.InformativeN);
        Assert.Equal(6,group.Wins);Assert.Equal(0,group.Losses);Assert.Equal(.03125,group.PValue!.Value,12);Assert.Equal(.03125,group.AdjustedPValue!.Value,12);
        Assert.Equal("matched-case-after-producer-rollup",group.Unit);Assert.False(group.UnderpoweredByConstruction);
        Assert.Equal(3,report.Cases.First().Baseline!.Uncertainty!.Census.Recorded);
    }
    [Fact]
    public void Compare_TwoSinglePointCases_KeepTheirUnknownTrialNAndExposeTheUnderpoweredCaseTest()
    {
        var a=Write("a",ids:["add","label"]);var b=Write("b",true,["add","label"]);
        var report=Service().Compare(new(a.Id,b.Id)).Data!;var group=Assert.Single(report.MatchedCaseInference);
        Assert.All(report.Cases,row=>Assert.Null(row.Baseline!.Uncertainty!.Census.Recorded));
        Assert.Equal(2,group.InformativeN);Assert.Equal(.5,group.PValue);Assert.Equal(.5,group.MinimumAttainableP);
        Assert.True(group.UnderpoweredByConstruction);Assert.Equal("not-established",report.Uncertainty);
    }
    [Fact]
    public void Compare_AllTiesOrMissingCases_DoNotProduceAnAgreementOrFiniteSignificanceClaim()
    {
        var a=Write("a",true);var b=Write("b",true);
        var ties=Assert.Single(Service().Compare(new(a.Id,b.Id)).Data!.MatchedCaseInference);
        Assert.Equal(1,ties.Ties);Assert.Equal(0,ties.InformativeN);Assert.Null(ties.PValue);Assert.Equal("no-informative-case-pairs",ties.NotEstablishedReason);
        var c=Write("c",missing:true);
        var missing=Assert.Single(Service().Compare(new(c.Id,b.Id)).Data!.MatchedCaseInference);
        Assert.Equal(1,missing.NotMeasuredPairs);Assert.Equal(0,missing.Ties);Assert.Null(missing.AdjustedPValue);
    }
    [Theory]
    [InlineData("lower_better",0,1,null)]
    [InlineData("none",0,0,"metric-has-no-benefit-direction")]
    public void Compare_MetricDirection_OrientsBenefitOrWithholdsTheTest(string direction,int wins,int losses,string? reason)
    {
        var a=Write("a");var b=Write("b",true);
        void Metric(JsonObject metrics)=>metrics["metrics"]!.AsArray().Single(metric=>(string?)metric!["id"]=="score")!["direction"]=direction;
        var aid=Rewrite(a,_=>{},Metric);var bid=Rewrite(b,_=>{},Metric);
        var group=Assert.Single(Service().Compare(new(aid,bid)).Data!.MatchedCaseInference);
        Assert.Equal(wins,group.Wins);Assert.Equal(losses,group.Losses);Assert.Equal(reason,group.NotEstablishedReason);
    }
    [Fact]
    public void Compare_WholePairRefusal_WithholdsEveryCaseFamilyTest()
    {
        var a=Write("a",trials:3);var b=Write("b",true,policy:'d',trials:3);
        var report=Service().Compare(new(a.Id,b.Id)).Data!;
        Assert.Equal(ComparisonVerdict.Incomparable,report.Verdict);Assert.Empty(report.MatchedCaseInference);
        Assert.Equal("withheld-incomparable",report.MatchedCaseInferenceState);
    }
    [Fact]
    public void Compare_DifferentMetricMeanings_KeepTheirCasePopulationsSeparateAndAdjustAcrossTheFamily()
    {
        string[] ids=["a","b","c","d"];
        var a=Write("a",ids:ids);var b=Write("b",true,ids);
        void Alternative(JsonObject root)
        {
            root["ext"]!["agenteval.comparison"]!["metric"]="alternative";
            root["scores"]!.AsArray().Single(score=>(string?)score!["metric"]=="score")!["metric"]="alternative";
        }
        void Metric(JsonObject metrics)
        {
            var definitions=metrics["metrics"]!.AsArray();
            if (definitions.Any(metric=>(string?)metric!["id"]=="alternative")) return;
            var alternative=definitions.Single(metric=>(string?)metric!["id"]=="score")!.DeepClone().AsObject();
            alternative["id"]="alternative";alternative["unit"]="seconds";definitions.Add(alternative);
        }
        Rewrite(a,Alternative,Metric,"c");Rewrite(b,Alternative,Metric,"c");
        var aid=Rewrite(a,Alternative,Metric,"d");var bid=Rewrite(b,Alternative,Metric,"d");
        var groups=Service().Compare(new(aid,bid)).Data!.MatchedCaseInference;
        Assert.Equal(2,groups.Count);Assert.Contains(groups,g=>g.Metric.Unit=="seconds");
        Assert.All(groups,g=>{Assert.Equal(2,g.FamilySize);Assert.Equal(2,g.InformativeN);Assert.Equal(.5,g.PValue!.Value,12);Assert.Equal(1,g.AdjustedPValue);Assert.Equal(1,g.MinimumAttainableAdjustedP);});
    }
}

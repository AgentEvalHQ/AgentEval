// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Models;
using AgentEval.Output;
using AgentEval.Results.Adapters.Comparison;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Integrity;
using AgentEval.Results.Writing;

namespace AgentEval.Results.Adapters.Tests.Native;

// Synthetic writer/read-model guards; these are not live-provider or usability acceptance.
public sealed class AefComparisonUncertaintyTests : IDisposable
{
    private readonly string _out = AefTestRuns.TempPath("comparison-uncertainty");
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    private string Write(string name, bool repeated = true, bool children = false)
    {
        var options = new AefEvalRunOptions
        {
            SubjectRef = "agent:unit", SubjectVersion = "prompt:unit", TargetMode = AefTargetMode.Mocked,
            DatasetName = "unit", DatasetBytes = Encoding.UTF8.GetBytes("[]"),
            Comparisons = new Dictionary<string, AefEvalComparisonPolicy>
            {
                ["case"] = new("sha256:" + new string('a', 64), "sha256:" + new string('b', 64), EvaluationInstrumentKind.Deterministic),
            },
        };
        using var session = AefEvalWriter.Start(Path.Combine(_out, name), options, Start,
            plannedTrials: repeated ? 2 : null, requirePasses: repeated ? 1 : null);
        TestResult Result(int score) => new()
        {
            TestName = "unit", Passed = score >= 80, Score = score,
            AssertionResults = children ? [AssertionResult.Undecidable("child", "not observed")] : [],
        };
        session.Add(Result(0), "case", 80);
        if (repeated) session.Add(Result(100), "case", 80);
        return session.Complete(Start.AddSeconds(1)).Directory;
    }

    private static void Reseal(string directory, Action<JsonObject> change)
    {
        var lines = AefTestRuns.Results(directory);
        change(lines.Single(line => line["trial"] is null && (string?)line["path"] == "case"));
        File.WriteAllText(Path.Combine(directory, "results.ndjson"),
            string.Join("\n", lines.Select(line => line.ToJsonString(new() { WriteIndented = false }))) + "\n");
        File.Delete(Path.Combine(directory, "seal.json"));
        AefSealer.Seal(directory);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
    }

    [Fact]
    public void Read_RepeatedRootWithChildren_DoesNotCountChildrenAsExtraTrials()
    {
        var run = new AefComparisonReader().Read(Write("children", children: true));
        var population = Assert.Single(run.TrialPopulations).Value;
        Assert.Equal("arithmetic-mean-of-measured-trials", population.ScoreAggregation);
        Assert.Equal(new long[] { 0, 1 }, population.Trials.Select(trial => trial.Trial));
        Assert.Equal(new double?[] { 0, 100 }, population.Trials.Select(trial => trial.Score));
        Assert.Equal(2, Assert.Single(run.Observations).Value.Trials);
        Assert.Equal("results", population.Source);
        Assert.Null(population.ReportedInterval);
    }

    [Fact]
    public void Read_SingleObservation_DoesNotInventARepeatPopulation()
    {
        var run = new AefComparisonReader().Read(Write("single", repeated: false));
        Assert.Empty(Assert.Single(run.TrialPopulations).Value.Trials);
        Assert.Null(Assert.Single(run.Observations).Value.Trials);
        Assert.Null(Assert.Single(run.TrialPopulations).Value.ScoreAggregation);
    }

    [Theory]
    [InlineData(null, ComparabilityAxisState.Unpinned)]
    [InlineData("median", ComparabilityAxisState.Match)]
    public void Compare_RecordedAggregation_PreservesItsOwnAxis(string? aggregation, ComparabilityAxisState expected)
    {
        var directory = Write("aggregation");
        Reseal(directory, line => line["ext"]!["agenteval.comparison"]!["trialScoreAggregation"] = aggregation);
        var run = new AefComparisonReader().Read(directory);
        var comparison = run.CompareTo(run);
        Assert.Equal(expected, Assert.Single(comparison.Scenarios.Single().Axes, axis => axis.Name == "trialScoreAggregation").State);
        if (aggregation is null) Assert.Equal(ComparisonVerdict.Incomparable, run.CompareTo(run, strict: true).Verdict);
    }

    [Fact]
    public void Compare_ChangedAggregation_RefusesTheDelta()
    {
        var baseline = Write("baseline"); var candidate = Write("candidate");
        Reseal(candidate, line => line["ext"]!["agenteval.comparison"]!["trialScoreAggregation"] = "median");
        var reader = new AefComparisonReader();
        var comparison = reader.Read(baseline).CompareTo(reader.Read(candidate));
        Assert.Equal(ComparisonVerdict.Incomparable, comparison.Verdict);
        Assert.Contains(comparison.Scenarios.Single().Blocking, axis => axis.Name == "trialScoreAggregation");
    }

    [Fact]
    public void Read_ProducerInterval_RetainsItsLevelMethodAndSelectedMetricBinding()
    {
        var directory = Write("reported");
        Reseal(directory, line => line["uncertainty"] = new JsonObject
        {
            ["ci"] = new JsonObject { ["low"] = 10, ["high"] = 90, ["level"] = .9, ["method"] = "producer-method" },
        });
        var interval = Assert.Single(new AefComparisonReader().Read(directory).TrialPopulations).Value.ReportedInterval!;
        Assert.Equal(10, interval.Lower); Assert.Equal(90, interval.Upper); Assert.Equal(.9, interval.Level);
        Assert.Equal("producer-method", interval.Method); Assert.True(interval.SelectedMetricBound);
    }

    [Fact]
    public void Read_MalformedAggregation_RefusesInsteadOfInferringTheScalarMeaning()
    {
        var directory = Write("malformed");
        Reseal(directory, line => line["ext"]!["agenteval.comparison"]!["trialScoreAggregation"] = 42);
        Assert.Contains("trial score aggregation", Assert.Throws<InvalidDataException>(() => new AefComparisonReader().Read(directory)).Message);
    }

    public void Dispose() => AefTestRuns.Delete(_out);
}

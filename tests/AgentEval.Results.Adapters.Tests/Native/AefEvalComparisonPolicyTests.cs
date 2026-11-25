// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text;
using AgentEval.Models;
using AgentEval.Output;
using AgentEval.Results.Adapters.Comparison;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Integrity;
using AgentEval.Results.Writing;

namespace AgentEval.Results.Adapters.Tests.Native;

// Writer/read-model guards over synthetic unit data; actual provider acceptance is retained separately by MC.
public sealed class AefEvalComparisonPolicyTests : IDisposable
{
    private readonly string _out = AefTestRuns.TempPath("native-eval-comparison");
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
    private static AefEvalComparisonPolicy Policy(string policy = "a", string stimulus = "b") =>
        new("sha256:" + new string(policy[0], 64), "sha256:" + new string(stimulus[0], 64), EvaluationInstrumentKind.Deterministic, "subject-x");
    private static AefEvalRunOptions Options(AefEvalComparisonPolicy? policy, AefContentCapture capture = AefContentCapture.On) => new()
    {
        SubjectRef = "agent:unit", SubjectVersion = "prompt:unit", TargetMode = AefTargetMode.Mocked,
        DatasetName = "unit-dataset", DatasetBytes = Encoding.UTF8.GetBytes("[]"), ContentCapture = capture,
        Comparisons = policy is null ? null : new Dictionary<string, AefEvalComparisonPolicy> { ["case"] = policy },
    };
    private string Write(string name, bool passed, AefEvalComparisonPolicy? policy, AefContentCapture capture = AefContentCapture.On)
    {
        using var session = AefEvalWriter.Start(Path.Combine(_out, name), Options(policy, capture), Start);
        session.Add(new TestResult { TestName = "unit", Passed = passed, Score = passed ? 100 : 0, ActualOutput = "private output" },
            "case", 80, new AefNativeContent { Input = "private input", Expected = "private reference" });
        return session.Complete(Start.AddSeconds(1)).Directory;
    }
    [Fact]
    public void NativePolicy_RecordedAtProduction_EnablesTheExistingComparisonEngine()
    {
        var baseline = Write("baseline", false, Policy()); var candidate = Write("candidate", true, Policy());
        var reader = new AefComparisonReader(); var left = reader.Read(baseline); var right = reader.Read(candidate);
        var comparison = left.CompareTo(right);
        Assert.Equal(ComparisonVerdict.Comparable, comparison.Verdict);
        Assert.Equal(100, Assert.Single(comparison.Scenarios).ScoreDelta);
        Assert.Equal(80, left.Scenarios.Single().Comparability!.EffectiveBar);
        Assert.Equal(EvaluationInstrumentKind.Deterministic, left.Scenarios.Single().Comparability!.InstrumentKind);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(baseline).Outcome);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(candidate).Outcome);
    }
    [Theory]
    [InlineData("c", "b", "evaluationPolicyDigest")]
    [InlineData("a", "d", "stimulus")]
    public void NativePolicy_ChangedGradingOrStimulus_StillRefuses(string policy, string stimulus, string blockedAxis)
    {
        var reader = new AefComparisonReader();
        var comparison = reader.Read(Write("a", false, Policy())).CompareTo(reader.Read(Write("b", true, Policy(policy, stimulus))));
        Assert.Equal(ComparisonVerdict.Incomparable, comparison.Verdict);
        Assert.Contains(comparison.Scenarios.Single().Blocking, axis => axis.Name == blockedAxis);
    }
    [Fact]
    public void NativePolicy_CaptureOff_OmitsStimulusAndContentWithoutInventingAnAgreement()
    {
        var directory = Write("off", true, Policy(), AefContentCapture.Off);
        var reader = new AefComparisonReader(); var run = reader.Read(directory);
        Assert.Null(run.Scenarios.Single().StimulusHash);
        Assert.NotNull(run.Scenarios.Single().Comparability);
        Assert.Equal(ComparisonVerdict.Incomparable, run.CompareTo(run, strict: true).Verdict);
        var text = string.Concat(Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.DoesNotContain("private input", text); Assert.DoesNotContain("private reference", text); Assert.DoesNotContain("private output", text);
    }
    [Fact]
    public void NativePolicy_LegacyCallerWithoutPolicy_RemainsUnrecordedAndRefused()
    {
        var run = new AefComparisonReader().Read(Write("legacy", true, null));
        Assert.Null(run.Scenarios.Single().Comparability);
        Assert.Equal(ComparisonVerdict.Incomparable, run.CompareTo(run).Verdict);
    }
    [Fact]
    public void NativePolicy_CriteriaAndAssertionChildren_RetainOneSelectedRootAndActualJudge()
    {
        using var session = AefEvalWriter.Start(_out, Options(Policy()) with { JudgeModel = "judge-x" }, Start);
        session.Add(new TestResult
        {
            TestName = "unit", Passed = false, Score = 75,
            CriteriaResults = [new AgentEval.Core.CriterionResult { Criterion = "private grading text", Met = true }],
            AssertionResults = [AssertionResult.Undecidable("private assertion", "private reason")],
        }, "case", 80);
        var directory = session.Complete(Start.AddSeconds(1)).Directory;
        var lines = AefTestRuns.Results(directory);
        Assert.True(lines.Count > 1);
        Assert.Null(lines.Single(line => (string?)line["path"] == "case")["annotator"]);
        Assert.All(lines, line => Assert.NotNull(line["ext"]?["agenteval.comparison"]));
        var run = new AefComparisonReader().Read(directory);
        var facts = Assert.Single(run.Scenarios).Comparability!;
        Assert.Equal(EvaluationInstrumentKind.Model, facts.InstrumentKind); Assert.Equal("judge-x", facts.Judge!.ModelId);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
    }
    [Theory]
    [InlineData(false, EvaluationInstrumentKind.Model)]
    [InlineData(true, EvaluationInstrumentKind.Unknown)]
    public void NativePolicy_TrialScoreGraders_RetainsUniformJudgeAndMarksMixedAttributionUnpinned(bool mixed, EvaluationInstrumentKind expected)
    {
        using var session = AefEvalWriter.Start(_out, Options(Policy()) with { JudgeModel = "judge-x" }, Start,
            plannedTrials: 2, requirePasses: 1);
        TestResult Graded() => new()
        {
            TestName = "unit", Passed = true, Score = 100,
            CriteriaResults = [new AgentEval.Core.CriterionResult { Criterion = "unit criterion", Met = true }],
        };
        session.Add(Graded(), "case", 80);
        session.Add(mixed ? new TestResult { TestName = "unit", Passed = true, Score = 100 } : Graded(), "case", 80);
        var directory = session.Complete(Start.AddSeconds(1)).Directory;
        var run = new AefComparisonReader().Read(directory);
        var facts = Assert.Single(run.Scenarios).Comparability!;
        Assert.Equal(expected, facts.InstrumentKind);
        if (mixed)
        {
            Assert.Null(facts.Judge);
            Assert.Contains(run.CompareTo(run).Scenarios.Single().Unpinned, axis => axis.Name == "judge");
            Assert.Equal(ComparisonVerdict.Incomparable, run.CompareTo(run, strict: true).Verdict);
        }
        else Assert.Equal("judge-x", facts.Judge!.ModelId);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
    }
    [Fact]
    public void NativePolicy_NamedMetricChildren_PreservesTheSelectedHarnessScoreAndCompletePartition()
    {
        using var session = AefEvalWriter.Start(_out, Options(Policy()), Start);
        session.Add(new TestResult { TestName = "unit", Passed = true, Score = 100 }, "case", 80);
        session.AddMetrics("case", [AgentEval.Core.MetricResult.Pass("code_quality", 90)]);
        var directory = session.Complete(Start.AddSeconds(1)).Directory;
        var scenario = Assert.Single(new AefComparisonReader().Read(directory).Scenarios);
        Assert.Equal(100, scenario.Score);
        Assert.All(AefTestRuns.Results(directory), line => Assert.NotNull(line["ext"]?["agenteval.comparison"]));
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
    }
    [Fact]
    public void NativePolicy_Trials_SelectsOnlyTheRollupWithoutCallingPassCountAMeanScoreBar()
    {
        using var session = AefEvalWriter.Start(_out, Options(Policy()), Start, plannedTrials: 2, requirePasses: 1);
        session.Add(new TestResult { TestName = "unit", Passed = false, Score = 0 }, "case", 80);
        session.Add(new TestResult { TestName = "unit", Passed = true, Score = 100 }, "case", 80);
        var directory = session.Complete(Start.AddSeconds(1)).Directory;
        var scenario = Assert.Single(new AefComparisonReader().Read(directory).Scenarios);
        Assert.Equal(50, scenario.Score); Assert.True(scenario.Passed); Assert.Null(scenario.Comparability!.EffectiveBar);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
    }
    [Fact]
    public void NativePolicy_IntegralJsonTrialNumbers_PreserveRecordedCountsWithoutRequiringOneLexicalForm()
    {
        using var session = AefEvalWriter.Start(_out, Options(Policy()) with { Seal = false }, Start, plannedTrials: 2, requirePasses: 1);
        session.Add(new TestResult { TestName = "unit", Passed = true, Score = 100 }, "case", 80);
        session.Add(new TestResult { TestName = "unit", Passed = true, Score = 100 }, "case", 80);
        var directory = session.Complete(Start.AddSeconds(1)).Directory;
        var file = Path.Combine(directory, "results.ndjson");
        var original = File.ReadAllText(file);
        var lexical = original.Replace("\"n\":2", "\"n\":2.0", StringComparison.Ordinal)
            .Replace("\"passed\":2", "\"passed\":2e0", StringComparison.Ordinal);
        Assert.NotEqual(original, lexical);
        File.WriteAllText(file, lexical); // Change this synthetic fixture before its first seal, never a live sealed run.
        AefSealer.Seal(directory);
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(directory).Outcome);
        var observation = Assert.Single(new AefComparisonReader().Read(directory).Observations).Value;
        Assert.Equal(2, observation.Trials); Assert.Equal(2, observation.PassedTrials);
    }
    [Fact]
    public void NativePolicy_MissingCasePolicy_RefusesAnIncompleteComparisonTree()
    {
        using var session = AefEvalWriter.Start(_out, Options(Policy()), Start);
        Assert.Throws<ArgumentException>(() => session.Add(new TestResult { TestName = "other", Passed = true, Score = 100 }, "other"));
    }
    public void Dispose() => AefTestRuns.Delete(_out);
}

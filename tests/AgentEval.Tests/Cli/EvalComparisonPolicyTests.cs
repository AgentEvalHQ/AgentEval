// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Cli.Infrastructure;
using AgentEval.Cli.Commands;
using AgentEval.Models;
using AgentEval.Output;
using AgentEval.Results.Adapters.Comparison;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.Tests.Cli;

public sealed class EvalComparisonPolicyTests
{
    private static DatasetTestCase Case(string input = "question", string expected = "reference", int bar = 80) =>
        new() { Id = "case", Input = input, ExpectedOutput = expected, PassingScore = bar };
    private static SuiteDefinitionManifest Definition(int runs = 1) => DatasetSuiteDefinition.Create("dataset:fixed", "eval-definition-1",
        Encoding.UTF8.GetBytes("[]"), ["case"], new JsonObject { ["pipeline"] = "eval", ["runs"] = runs });
    private static AgentEval.Results.Adapters.Native.AefEvalComparisonPolicy Capture(DatasetTestCase row,
        string? subject = "subject-a", string? metrics = null, bool judge = false, int runs = 1) =>
        EvalComparisonPolicy.Capture([row], ["case"], Definition(runs), judge, metrics, subject)["case"];

    [Theory]
    [InlineData("other question", "reference")]
    [InlineData("question", "other reference")]
    public void Capture_ChangedInputOrReference_ChangesStimulusWithoutChangingGradingPolicy(string input, string expected)
    {
        var baseline = Capture(Case()); var candidate = Capture(Case(input, expected));
        Assert.NotEqual(baseline.StimulusHash, candidate.StimulusHash);
        Assert.Equal(baseline.EvaluationPolicyDigest, candidate.EvaluationPolicyDigest);
    }
    [Fact]
    public void Capture_ChangedBarOrTrialProtocol_ChangesAppliedPolicy()
    {
        var baseline = Capture(Case());
        Assert.NotEqual(baseline.EvaluationPolicyDigest, Capture(Case(bar: 90)).EvaluationPolicyDigest);
        Assert.NotEqual(baseline.EvaluationPolicyDigest, Capture(Case(), runs: 3).EvaluationPolicyDigest);
    }
    [Fact]
    public void Capture_ChangedSubjectModel_DoesNotRedefineTheInstrument()
    {
        var baseline = Capture(Case()); var candidate = Capture(Case(), subject: "subject-b");
        Assert.Equal(baseline.EvaluationPolicyDigest, candidate.EvaluationPolicyDigest);
        Assert.Equal(baseline.StimulusHash, candidate.StimulusHash); Assert.Equal("subject-b", candidate.SubjectModel);
    }
    [Theory]
    [InlineData(false, null, EvaluationInstrumentKind.Deterministic)]
    [InlineData(true, null, EvaluationInstrumentKind.Model)]
    [InlineData(false, "code_word_count", EvaluationInstrumentKind.Deterministic)]
    [InlineData(false, "llm_faithfulness", EvaluationInstrumentKind.Unknown)]
    [InlineData(false, "custom_metric", EvaluationInstrumentKind.Unknown)]
    public void Capture_InstrumentKnowledge_DoesNotCallAnUnattributedModelMetricCode(bool judge, string? metrics, EvaluationInstrumentKind expected) =>
        Assert.Equal(expected, Capture(Case(), metrics: metrics, judge: judge).InstrumentKind);

    [Fact]
    public void AefOptions_ChangedSubjectSampling_WritesComparableNativeResultsWithCapturedPolicy()
    {
        // Synthetic unit results exercise CLI configuration -> native writer -> existing reader, with no provider call.
        var root = Path.Combine(Path.GetTempPath(), "native-cli-compare-" + Guid.NewGuid().ToString("N"));
        try
        {
            var start = DateTimeOffset.UtcNow;
            string Write(string name, bool passed, float temperature)
            {
                var options = EvalCommand.AefOptions(new EvalOptions
                {
                    Dataset = new FileInfo(Path.Combine(root, "dataset.json")), Format = "json", Temperature = temperature,
                    Subject = "agent:unit", SubjectVersion = "prompt:" + name,
                }, "subject-" + name, AefTargetMode.Mocked, null, [Case()], Encoding.UTF8.GetBytes("[]"));
                Assert.NotNull(options.Comparisons);
                using var session = AefEvalWriter.Start(Path.Combine(root, name), options with { ContentCapture = AefContentCapture.On }, start);
                session.Add(new TestResult { TestName = "unit", Passed = passed, Score = passed ? 100 : 0 }, "case", 80);
                return session.Complete(DateTimeOffset.UtcNow).Directory;
            }
            var reader = new AefComparisonReader();
            var comparison = reader.Read(Write("baseline", false, 0)).CompareTo(reader.Read(Write("candidate", true, .5f)));
            Assert.Equal(ComparisonVerdict.Comparable, comparison.Verdict);
            Assert.Equal(100, Assert.Single(comparison.Scenarios).ScoreDelta);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}

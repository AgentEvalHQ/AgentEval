// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Memory.External.LongMemEval;
using AgentEval.Memory.External.Models;
using AgentEval.Memory.External.TypedMemEval;
using Xunit;

namespace AgentEval.Memory.Tests.DataLoading;

public sealed class MemoryExactQuestionSelectionTests
{
    private const string Corpus = """
        [
          {"question_id":"one","question_type":"single-session-user"},
          {"question_id":"two","question_type":"single-session-user"},
          {"question_id":"three","question_type":"temporal-reasoning"}
        ]
        """;

    [Fact]
    public void LoadFromJson_ExactSelection_UsesDeclaredOrderAndKeepsCorpusCount()
    {
        var input = new List<string> { "three", "one" };
        var options = new ExternalBenchmarkOptions { QuestionIds = input };
        input.Reverse();

        var selected = LongMemEvalDataLoader.LoadFromJson(Corpus, options, out int total);

        Assert.Equal(3, total);
        Assert.Equal(["three", "one"], selected.Select(e => e.QuestionId));
    }

    [Theory]
    [InlineData("one", "one")]
    [InlineData("one", "Three")]
    [InlineData("two", "")]
    public void LoadFromJson_InvalidExactSelection_RejectsTheWholeList(string first, string second)
    {
        Assert.Throws<BenchmarkQuestionSelectionException>(() =>
            LongMemEvalDataLoader.LoadFromJson(Corpus, new ExternalBenchmarkOptions { QuestionIds = [first, second] }));
    }

    [Fact]
    public void LoadFromJson_ExactSelectionAndSampleCap_RejectsConflictingOptions()
    {
        Assert.Throws<BenchmarkQuestionSelectionException>(() =>
            LongMemEvalDataLoader.LoadFromJson(Corpus, new ExternalBenchmarkOptions
            {
                QuestionIds = ["one"],
                MaxQuestions = 2
            }));
    }

    [Fact]
    public async Task TypedMemEval_ExactSelection_ReachesThePlanAndActualQuestions()
    {
        const TypedMemEvalVertical vertical = TypedMemEvalVertical.Episodic;
        var corpus = LongMemEvalDataLoader.LoadFromJson(TypedMemEvalCorpus.ReadJson(vertical), new());
        string[] requested = [corpus[1].QuestionId, corpus[0].QuestionId];
        var client = new TypedMemEvalGuardTests.VerdictChatClient("correct");
        var runner = new TypedMemEvalRunner(client);
        ExternalBenchmarkPlan? prepared = null;
        var result = await runner.RunWithProgressAsync(new TypedMemEvalGuardTests.RecordingAgent(), vertical,
            new TypedMemEvalOptions { QuestionIds = requested }, onCompleted: null, onPrepared: plan => prepared = plan);

        Assert.Equal(requested, prepared!.QuestionIds);
        Assert.Equal(requested, result.QuestionResults.Select(q => q.QuestionId));
        Assert.NotNull(result.Provenance!.SelectedQuestionIdFingerprint);
    }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AgentEval.Evals.Meta;
using AgentEval.Memory.External.Models;
using AgentEval.Memory.External.TypedMemEval;
using Microsoft.Extensions.AI;
using Xunit;

using static AgentEval.Memory.Tests.LongMemEvalStructuredJudgeTests;

namespace AgentEval.Memory.Tests;

public sealed class MemoryJudgeDispatchTests
{
    [Fact]
    public async Task LongMemEval_DefaultOptions_PreserveJudgmentBytes()
    {
        var result = await CreateJudge(Response("yes")).JudgeAsync("answer", Question());

        const string expected = """{"Status":0,"Correct":true,"RawScore":100,"Explanation":"Judge outcome: Yes","TokensUsed":0,"LlmCallCount":1,"AttemptCount":1,"PrimaryLlmCallCount":1,"RetryLlmCallCount":0,"AttemptsUsed":1,"SafeFailureCode":null}""";
        Assert.Equal(Encoding.UTF8.GetBytes(expected), JsonSerializer.SerializeToUtf8Bytes(result));
    }

    [Fact]
    public async Task TypedMemEval_DefaultOptions_PreserveJudgmentBytes()
    {
        var client = new RecordingChatClient(Response("""{"outcome":"correct"}"""));
        var judge = new TypedMemEvalJudge(client);

        var result = await JudgeEpisodicAsync(judge, new TypedMemEvalOptions());

        const string expected = """{"Outcome":0,"Reasoning":null,"RawResponse":null,"StaleValueAsserted":false,"ClaimedNoLongerKnown":false,"OrderedPairsCorrect":null,"OrderedPairsTotal":null,"QuestionAsks":null,"SafeFailureCode":null,"LlmCallCount":1,"PrimaryLlmCallCount":1,"RetryLlmCallCount":0,"AttemptsUsed":1,"TokensUsed":0,"SystemFingerprint":null}""";
        Assert.Equal(Encoding.UTF8.GetBytes(expected), JsonSerializer.SerializeToUtf8Bytes(result));
    }

    [Fact]
    public async Task LongMemEval_FormatFallbackAndRetry_RecordActualDispatches()
    {
        var judge = CreateJudge(
            () => throw new InvalidOperationException("unsupported response_format"),
            Response("partial", ChatFinishReason.Length),
            Response("""{"verdict":"yes"}"""));

        var result = await judge.JudgeAsync("answer", Question(), new ExternalBenchmarkOptions
        {
            CaptureJudgeDispatches = true,
            JudgeVerdictProtocol = JudgeVerdictProtocol.StructuredJson
        });

        Assert.Equal(JudgeOutcomeStatus.Yes, result.Status);
        Assert.Collection(result.JudgeDispatches!,
            call => Assert.Equal(new JudgeDispatch(1, 1024, JudgeDispatchOutcome.FormatRejected), call),
            call => Assert.Equal(new JudgeDispatch(1, 1024, JudgeDispatchOutcome.CutOff), call),
            call => Assert.Equal(new JudgeDispatch(2, 2048, JudgeDispatchOutcome.Verdict), call));
        Assert.Equal(result.LlmCallCount, result.JudgeDispatches!.Count);
    }

    [Fact]
    public async Task TypedMemEval_EmptyAndLength_RecordFixedBudgetsAndRetainAnInconclusiveOutcome()
    {
        var client = new RecordingChatClient(
            Response(""),
            Response("""{"outcome":"correct"}""", ChatFinishReason.Length));
        var result = await JudgeEpisodicAsync(new TypedMemEvalJudge(client),
            new TypedMemEvalOptions { CaptureJudgeDispatches = true });

        Assert.Null(result.Outcome);
        Assert.Equal("invalid_finish_reason", result.SafeFailureCode);
        Assert.Collection(result.JudgeDispatches!,
            call => Assert.Equal(new JudgeDispatch(1, 1500, JudgeDispatchOutcome.Empty), call),
            call => Assert.Equal(new JudgeDispatch(2, 1500, JudgeDispatchOutcome.CutOff), call));
    }

    [Fact]
    public async Task LongMemEval_ProviderTaskCancellationWithLiveCaller_RecordsTimeout()
    {
        var judge = CreateJudge(() => throw new TaskCanceledException("synthetic provider timeout"));
        var result = await judge.JudgeAsync("answer", Question(), new ExternalBenchmarkOptions
        {
            CaptureJudgeDispatches = true,
            MaxJudgeRetries = 0
        });

        Assert.Equal("timeout", result.SafeFailureCode);
        Assert.Equal(JudgeDispatchOutcome.Timeout, Assert.Single(result.JudgeDispatches!).Outcome);
    }

    [Fact]
    public async Task TypedMemEval_ProviderTaskCancellationWithLiveCaller_RecordsTimeout()
    {
        using var client = new RecordingChatClient(() => throw new TaskCanceledException("synthetic provider timeout"));
        var result = await JudgeEpisodicAsync(new TypedMemEvalJudge(client), new TypedMemEvalOptions
        {
            CaptureJudgeDispatches = true,
            MaxJudgeRetries = 0
        });

        Assert.Equal("timeout", result.SafeFailureCode);
        Assert.Equal(JudgeDispatchOutcome.Timeout, Assert.Single(result.JudgeDispatches!).Outcome);
    }

    [Fact]
    public async Task LongMemEval_CallerCancellationWithCapture_StillCancels()
    {
        using var cancellation = new CancellationTokenSource();
        var judge = CreateJudge(() =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            judge.JudgeAsync("answer", Question(), new ExternalBenchmarkOptions { CaptureJudgeDispatches = true }, cancellation.Token));
    }

    [Fact]
    public async Task LongMemEval_DecomposedQuestion_RecordsBudgetAndAttemptsPerPredicate()
    {
        var judge = CreateJudge(Response("partial", ChatFinishReason.Length), Response("yes"), Response("no"));

        var result = await judge.JudgeAsync("answer", Question(goldAnswer: "The dog is named Milo. The cat is named Lark."),
            new ExternalBenchmarkOptions
            {
                CaptureJudgeDispatches = true,
                JudgeDecompositionMode = JudgeDecompositionMode.PerPredicate
            });

        Assert.Equal(JudgeOutcomeStatus.No, result.Status);
        Assert.Collection(result.JudgeDispatches!,
            call => Assert.Equal(new JudgeDispatch(1, 1024, JudgeDispatchOutcome.CutOff, 0), call),
            call => Assert.Equal(new JudgeDispatch(2, 2048, JudgeDispatchOutcome.Verdict, 0), call),
            call => Assert.Equal(new JudgeDispatch(1, 1024, JudgeDispatchOutcome.Verdict, 1), call));
    }

    [Fact]
    public async Task LongMemEval_VerdictCapture_ProjectsParsedAndRejectedPredicates()
    {
        var judge = CreateJudge(Response("""{"verdict":"yes","reasoning":"synthetic private rationale"}"""),
            Response("""{"verdict":"unknown"}"""));
        var result = await judge.JudgeAsync("answer", Question(goldAnswer: "The dog is named Milo. The cat is named Lark."),
            new ExternalBenchmarkOptions
            {
                CaptureJudgeVerdict = true,
                JudgeVerdictProtocol = JudgeVerdictProtocol.StructuredJson,
                JudgeDecompositionMode = JudgeDecompositionMode.PerPredicate,
                MaxJudgeRetries = 0
            });

        var verdict = Assert.IsType<BenchmarkJudgeVerdict>(result.JudgeVerdict);
        Assert.Equal("1.0", verdict.Version);
        Assert.Equal(BenchmarkJudgeContract.LongMemEvalJson, verdict.Contract);
        Assert.Equal(BenchmarkVerdictState.Aggregated, verdict.State);
        Assert.Collection(verdict.Predicates!,
            row =>
            {
                Assert.Equal(0, row.Index);
                Assert.True(row.Correct);
                Assert.Equal(BenchmarkVerdictState.Parsed, row.State);
            },
            row =>
            {
                Assert.Equal(1, row.Index);
                Assert.Null(row.Correct);
                Assert.Equal(BenchmarkVerdictState.Rejected, row.State);
                Assert.NotNull(row.Reason);
            });
        var json = JsonSerializer.Serialize(verdict);
        Assert.DoesNotContain("Milo", json);
        Assert.DoesNotContain("synthetic private rationale", json);
        Assert.Equal(verdict.Contract, JsonSerializer.Deserialize<BenchmarkJudgeVerdict>(json)!.Contract);
    }

    [Theory]
    [InlineData("value", BenchmarkJudgeBranch.Value)]
    [InlineData("synthetic provider text", null)]
    public async Task TypedMemEval_VerdictCapture_ProjectsOnlyAllowedDiscriminator(
        string branch, BenchmarkJudgeBranch? expectedBranch)
    {
        using var client = new RecordingChatClient(Response(JsonSerializer.Serialize(new
        {
            outcome = "correct",
            question_asks = branch,
            reasoning = "synthetic private rationale"
        })));
        var descriptor = TypedMemEvalVerticals.For(TypedMemEvalVertical.Bitemporal);
        var options = new TypedMemEvalOptions { CaptureJudgeVerdict = true, MaxJudgeRetries = 0 }.ToExternalOptions(descriptor);
        var result = await new TypedMemEvalJudge(client).JudgeAsync("response", "question", "answer", descriptor.Vertical,
            new TypedMemEvalExtension
            {
                Vertical = descriptor.Slug, Shape = "as-of-value", GoldSessionIndices = [0], SessionIds = ["session"]
            }, options);

        var verdict = Assert.IsType<BenchmarkJudgeVerdict>(result.JudgeVerdict);
        Assert.Equal(BenchmarkVerdictState.Parsed, verdict.State);
        Assert.Equal(TypedMemEvalOutcome.Correct, verdict.TypedOutcome);
        Assert.Equal(expectedBranch, verdict.Branch);
        Assert.DoesNotContain("synthetic", JsonSerializer.Serialize(verdict));
    }

    [Fact]
    public async Task TypedMemEval_ProviderRateLimit_SurvivesTheRunnerAsASafeDispatchOutcome()
    {
        var client = new RecordingChatClient(
            () => throw new HttpRequestException("synthetic provider response", null, HttpStatusCode.TooManyRequests));
        var runner = new TypedMemEvalRunner(client);
        var result = await runner.RunAsync(new TypedMemEvalGuardTests.RecordingAgent(),
            TypedMemEvalVertical.Episodic, new TypedMemEvalOptions
            {
                MaxQuestions = 1,
                MaxJudgeRetries = 0,
                CaptureJudgeDispatches = true,
                CaptureJudgeVerdict = true
            });

        var question = Assert.Single(result.QuestionResults);
        Assert.Equal(new JudgeDispatch(1, 1500, JudgeDispatchOutcome.RateLimited),
            Assert.Single(question.JudgeDispatches!));
        Assert.DoesNotContain("synthetic provider response", JsonSerializer.Serialize(question.JudgeDispatches));
        Assert.Equal(BenchmarkVerdictState.Unavailable, question.JudgeVerdict?.State);
        Assert.Equal("provider_error", question.JudgeVerdict?.Reason);
        Assert.Null(question.JudgeVerdict?.TypedOutcome);
    }

    [Theory]
    [InlineData(49, true)]
    [InlineData(50, false)]
    public async Task TypedMemEval_PercentLimit_UsesSelectedApplicableQuestionsAndKeepsTheAuditRows(
        int limit, bool expectedExceeded)
    {
        var client = new RecordingChatClient(
            Response("partial", ChatFinishReason.Length),
            Response("""{"outcome":"correct"}"""));
        var runner = new TypedMemEvalRunner(client);
        var result = await runner.RunAsync(new TypedMemEvalGuardTests.RecordingAgent(),
            TypedMemEvalVertical.Episodic, new TypedMemEvalOptions
            {
                MaxQuestions = 2,
                MaxJudgeRetries = 0,
                MaxInconclusive = new JudgeInconclusiveLimit(limit, IsPercentage: true)
            });

        var integrity = Assert.IsType<BenchmarkJudgeIntegrity>(result.JudgeIntegrity);
        Assert.Equal(expectedExceeded, integrity.LimitExceeded);
        Assert.Equal(2, integrity.ApplicableQuestions);
        Assert.Equal(1, integrity.Inconclusive);
        Assert.Equal(1, integrity.Correct);
        Assert.Equal(1, integrity.InconclusiveByReason[JudgeDispatchOutcome.CutOff]);
        Assert.Equal(2, result.QuestionResults.Count);
        Assert.All(result.QuestionResults, question => Assert.NotNull(question.JudgeDispatches));
        Assert.Equal<double?>(expectedExceeded ? null : 100d, result.OverallAccuracy);
        Assert.Equal<double?>(expectedExceeded ? null : 100d, result.TaskAveragedAccuracy);

        var projected = TypedMemEvalEvalResultAdapter.ToEvalResult(result);
        Assert.Equal(expectedExceeded ? MeasurementState.NotMeasured : MeasurementState.Measured,
            projected.Score.Measurement);

        if (expectedExceeded)
        {
            Assert.All(projected.Details.SubResults!, shape => Assert.Equal(MeasurementState.NotMeasured, shape.Score.Measurement));
            Assert.Equal(MeasurementState.NotMeasured, TypedMemEvalEvalResultAdapter.ToEvalResult([result, result]).Score.Measurement);
            Assert.Throws<TypedMemEvalRunSetMismatchException>(() => { _ = TypedMemEvalRunSet.Summarize([result, result]); });
        }
    }

    private static Task<TypedMemEvalJudgment> JudgeEpisodicAsync(
        TypedMemEvalJudge judge, TypedMemEvalOptions options)
    {
        var descriptor = TypedMemEvalVerticals.For(TypedMemEvalVertical.Episodic);
        var extension = new TypedMemEvalExtension
        {
            Vertical = descriptor.Slug,
            Shape = "assistant-stated",
            GoldSessionIndices = [0],
            SessionIds = ["first"]
        };

        return judge.JudgeAsync("answer", "What did we decide?", "answer",
            descriptor.Vertical, extension, options.ToExternalOptions(descriptor));
    }
}

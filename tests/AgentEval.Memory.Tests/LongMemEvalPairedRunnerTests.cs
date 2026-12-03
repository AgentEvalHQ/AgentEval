// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json;
using AgentEval.Core;
using AgentEval.Memory.External.LongMemEval;
using AgentEval.Memory.External.Models;
using AgentEval.Memory.Models;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgentEval.Memory.Tests;

public sealed class LongMemEvalPairedRunnerTests
{
    [Fact]
    public async Task RunPairedAsync_NormalThenOracle_KeepsIdsScoresCountersAndEvidenceSeparate()
    {
        using var dataset = Dataset.Create();
        var normalCompleted = false;
        var normalEvidence = new QuestionEvidenceEnvelope
        {
            SchemaVersion = QuestionEvidenceEnvelope.CurrentSchemaVersion,
            Retrieved =
            [
                new EvidenceReference
                {
                    Id = "normal-reference",
                    Rank = 1,
                    SourceSessionId = "answer-session",
                    SourceTurnIndex = 0
                }
            ]
        };
        var normalAgent = new RecordingAgent(() =>
        {
            normalCompleted = true;
            return new AgentResponse
            {
                Text = "normal answer",
                AdditionalProperties = new Dictionary<string, object?>
                {
                    [LongMemEvalEvidenceCapture.ReservedPropertyKey] = normalEvidence
                }
            };
        });
        var oracleClient = new RecordingChatClient(
            "same-model",
            () =>
            {
                Assert.True(normalCompleted);
                return "oracle answer";
            });
        var judge = new RecordingChatClient("judge-model", () => "no", () => "yes");
        var runner = LongMemEvalBenchmarkRunner.Create(judge, dataset.Path);

        var paired = await runner.RunPairedAsync(
            normalAgent,
            Config("normal-memory-agent", "same-model"),
            oracleClient,
            Config("retrieval-disabled-oracle", "same-model"),
            Options(dataset.Path));

        Assert.Equal(["q-paired"], paired.SelectedQuestionIds);
        Assert.Equal(
            paired.SelectedQuestionIds,
            paired.Normal.QuestionResults.Select(question => question.QuestionId));
        Assert.Equal(
            paired.SelectedQuestionIds,
            paired.Oracle.QuestionResults.Select(question => question.QuestionId));
        Assert.Equal(0, paired.Normal.OverallAccuracy);
        Assert.Equal(100, paired.Oracle.OverallAccuracy);
        Assert.Equal(100, paired.OracleGapPercentagePoints);
        Assert.Equal(2, paired.Normal.TotalLlmCalls);
        Assert.Equal(2, paired.Oracle.TotalLlmCalls);
        Assert.Equal("same-model", paired.NormalAnswerModel.ModelId);
        Assert.Equal("same-model", paired.OracleAnswerModel.ModelId);
        Assert.Equal("same-model", paired.OracleAnswerModel.ClientReportedModelId);
        Assert.Equal("judge-model", paired.JudgeModelId);
        var selectedAsList = Assert.IsAssignableFrom<IList<string>>(paired.SelectedQuestionIds);
        Assert.Throws<NotSupportedException>(() => selectedAsList.Add("mutation"));

        var roundTripped = JsonSerializer.Deserialize<LongMemEvalPairedResult>(
            JsonSerializer.Serialize(paired));
        Assert.NotNull(roundTripped);
        Assert.Equal(paired.Plan!.PairId, roundTripped.Plan!.PairId);
        Assert.Equal(paired.Plan.Source.SelectedInputsDigest, roundTripped.Plan.Source.SelectedInputsDigest);
        Assert.Equal(paired.Plan.Source.QuestionIds, roundTripped.Plan.Source.QuestionIds);
        var configuration = roundTripped.Plan.Source.Configuration;
        configuration["MaxQuestions"] = 999;
        Assert.NotEqual(999, (int?)roundTripped.Plan.Source.Configuration["MaxQuestions"]);
        Assert.Equal(paired.SelectedQuestionIds, roundTripped.SelectedQuestionIds);
        Assert.Equal(100, roundTripped.OracleGapPercentagePoints);

        var normalQuestion = Assert.Single(paired.Normal.QuestionResults);
        Assert.Single(normalQuestion.Evidence!.Retrieved);
        var oracleQuestion = Assert.Single(paired.Oracle.QuestionResults);
        Assert.Null(oracleQuestion.Evidence);
        Assert.Equal(EvidenceObservationStatus.NotObserved, oracleQuestion.EvidenceDiagnostics!.Status);

        var oraclePayload = string.Join(
            "\n",
            Assert.Single(oracleClient.Calls).Select(message => message.Text));
        Assert.Contains("oracle evidence", oraclePayload);
        Assert.DoesNotContain("distractor evidence", oraclePayload);
        Assert.DoesNotContain("gold answer", oraclePayload);
        Assert.DoesNotContain("answer-session", oraclePayload);
        Assert.DoesNotContain("has_answer", oraclePayload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("answer_session_ids", oraclePayload, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunPairedAsync_MismatchedDeclaredAnswerModels_FailsBeforeAnyExecution()
    {
        var normal = new RecordingAgent(() => new AgentResponse { Text = "unused" });
        var oracle = new RecordingChatClient("oracle-model", () => "unused");
        var judge = new RecordingChatClient("judge-model", () => "unused");
        var runner = LongMemEvalBenchmarkRunner.Create(judge, "missing-dataset.json");

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            runner.RunPairedAsync(
                normal,
                Config("normal", "model-a"),
                oracle,
                Config("oracle", "model-b"),
                new ExternalBenchmarkOptions { MaxJudgeRetries = 0 }));

        Assert.Equal("oracleConfig", error.ParamName);
        Assert.Equal(0, normal.CallCount);
        Assert.Empty(oracle.Calls);
        Assert.Empty(judge.Calls);
    }

    [Fact]
    public async Task RunPairedAsync_NormalRunDoesNotComplete_DoesNotCreateOracleAnswerPath()
    {
        using var dataset = Dataset.Create();
        var normal = new RecordingAgent(() => new AgentResponse { Text = "normal answer" });
        var oracle = new RecordingChatClient("same-model", () => "must not run");
        var judge = new RecordingChatClient("judge-model", () => string.Empty);
        var runner = LongMemEvalBenchmarkRunner.Create(judge, dataset.Path);
        var options = new ExternalBenchmarkOptions
        {
            DatasetPath = dataset.Path,
            MaxJudgeRetries = 0,
            JudgeFailurePolicy = JudgeFailurePolicy.FailRun,
            HistoryInjectionMode = HistoryInjectionMode.StructuredChatHistory
        };

        await Assert.ThrowsAsync<LongMemEvalJudgeException>(() =>
            runner.RunPairedAsync(
                normal,
                Config("normal", "same-model"),
                oracle,
                Config("oracle", "same-model"),
                options));

        Assert.Equal(1, normal.CallCount);
        Assert.Empty(oracle.Calls);
        Assert.Single(judge.Calls);
    }

    [Fact]
    public async Task RunPairedWithProgressAsync_CapturesOneSelectionBeforeCallsAndDistinctOracleAfterNormal()
    {
        using var dataset = Dataset.Create();
        var events = new List<string>();
        var normal = new RecordingAgent(() => { events.Add("normal-call"); return new AgentResponse { Text = "normal answer" }; });
        var oracle = new RecordingChatClient("same-model", () => { events.Add("oracle-call"); return "oracle answer"; });
        var judge = new RecordingChatClient("judge-model", () => "no", () => "yes");
        var runner = LongMemEvalBenchmarkRunner.Create(judge, dataset.Path);
        LongMemEvalPairedPlan? captured = null;
        var arms = new Dictionary<LongMemEvalArm, ExternalBenchmarkPlan>();
        var result = await runner.RunPairedWithProgressAsync(normal, Config("normal", "same-model"), oracle,
            Config("oracle", "same-model"), Options(dataset.Path), new()
            {
                OnPrepared = plan =>
                {
                    captured = plan;
                    events.Add("prepared");
                    Assert.Equal(0, normal.CallCount);
                    Assert.Empty(oracle.Calls);
                    Assert.Empty(judge.Calls);
                    Assert.DoesNotContain("gold answer", JsonSerializer.Serialize(plan));
                    Assert.DoesNotContain("oracle evidence", JsonSerializer.Serialize(plan));
                    // Both arms must use the already selected entries, never re-open the source.
                    File.WriteAllText(dataset.Path, "[]");
                    plan.Source.Configuration["MaxQuestions"] = 999;
                },
                OnArmPrepared = (arm, plan) => { arms.Add(arm, plan); events.Add(arm + "-prepared"); },
                OnQuestionCompleted = (arm, question) => { Assert.Equal("q-paired", question.QuestionId); events.Add(arm + "-question"); },
                OnArmCompleted = (arm, _) => events.Add(arm + "-complete"),
            });
        Assert.Same(captured, result.Plan);
        Assert.Same(captured!.Source, arms[LongMemEvalArm.Normal]);
        Assert.Equal(new[] { "q-paired" }, result.SelectedQuestionIds);
        Assert.Equal(arms[LongMemEvalArm.Normal].QuestionIds, arms[LongMemEvalArm.Oracle].QuestionIds);
        Assert.NotEqual(arms[LongMemEvalArm.Normal].SelectedInputsDigest, arms[LongMemEvalArm.Oracle].SelectedInputsDigest);
        Assert.Equal("same-model", captured.NormalAnswerModel.ModelId);
        Assert.Equal("judge-model", captured.JudgeModelId);
        Assert.Equal(new[] { "prepared", "Normal-prepared", "normal-call", "Normal-question", "Normal-complete",
            "Oracle-prepared", "oracle-call", "Oracle-question", "Oracle-complete" }, events);
    }

    [Theory]
    [InlineData("prepared", 0, 0)]
    [InlineData("normal-question", 1, 0)]
    [InlineData("normal-complete", 1, 0)]
    [InlineData("oracle-prepared", 1, 0)]
    [InlineData("oracle-question", 1, 1)]
    public async Task RunPairedWithProgressAsync_ObserverStopsExecution_PreservesOnlyObservedArmProgress(string stop, int normalCalls, int oracleCalls)
    {
        using var dataset = Dataset.Create();
        var normal = new RecordingAgent(() => new AgentResponse { Text = "normal answer" });
        var oracle = new RecordingChatClient("same-model", () => "oracle answer");
        var judge = new RecordingChatClient("judge-model", () => "yes", () => "yes");
        var runner = LongMemEvalBenchmarkRunner.Create(judge, dataset.Path);
        var questions = new List<LongMemEvalArm>();
        void Stop(string stage) { if (stage == stop) throw new InvalidOperationException("observer stopped"); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunPairedWithProgressAsync(normal,
            Config("normal", "same-model"), oracle, Config("oracle", "same-model"), Options(dataset.Path), new()
            {
                OnPrepared = _ => Stop("prepared"),
                OnArmPrepared = (arm, _) => Stop(arm.ToString().ToLowerInvariant() + "-prepared"),
                OnQuestionCompleted = (arm, _) => { questions.Add(arm); Stop(arm.ToString().ToLowerInvariant() + "-question"); },
                OnArmCompleted = (arm, _) => Stop(arm.ToString().ToLowerInvariant() + "-complete"),
            }));
        Assert.Equal(normalCalls, normal.CallCount);
        Assert.Equal(oracleCalls, oracle.Calls.Count);
        Assert.Equal(normalCalls + oracleCalls, questions.Count);
    }

    [Fact]
    public async Task RunPairedWithProgressAsync_CancelAfterNormal_PreventsOraclePreparation()
    {
        using var dataset = Dataset.Create();
        using var cancel = new CancellationTokenSource();
        var normal = new RecordingAgent(() => new AgentResponse { Text = "normal answer" });
        var oracle = new RecordingChatClient("same-model", () => "must not run");
        var judge = new RecordingChatClient("judge-model", () => "yes");
        var prepared = new List<LongMemEvalArm>();
        ExternalBenchmarkResult? completedNormal = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LongMemEvalBenchmarkRunner.Create(judge, dataset.Path)
            .RunPairedWithProgressAsync(normal, Config("normal", "same-model"), oracle, Config("oracle", "same-model"),
                Options(dataset.Path), new()
                {
                    OnArmPrepared = (arm, _) => prepared.Add(arm),
                    OnArmCompleted = (_, result) => { completedNormal = result; cancel.Cancel(); },
                }, cancel.Token));
        Assert.Equal(new[] { LongMemEvalArm.Normal }, prepared);
        Assert.NotNull(completedNormal);
        Assert.Empty(oracle.Calls);
    }

    private static AgentBenchmarkConfig Config(string name, string modelId) => new()
    {
        AgentName = name,
        ModelId = modelId,
        ModelVersion = "2026-07-01",
        Temperature = 0,
        MaxTokens = 512
    };

    [Fact]
    public async Task RunPairedAsync_ExactQuestionsAndUncleanOracle_KeepsTheSharedOrderAndWithholdsTheGap()
    {
        using var dataset = Dataset.Create("first", "second");
        var agent = new RecordingAgent(() => new AgentResponse { Text = "answer" });
        var oracle = new RecordingChatClient("answer-model", () => "answer", () => "answer");
        var judge = new RecordingChatClient("judge-model", () => "yes", () => "yes", () => "", () => "yes");
        var runner = LongMemEvalBenchmarkRunner.Create(judge, dataset.Path);
        string[] selected = ["second", "first"];

        var result = await runner.RunPairedAsync(agent, Config("normal", "answer-model"),
            oracle, Config("oracle", "answer-model"), new ExternalBenchmarkOptions
            {
                QuestionIds = selected,
                MaxJudgeRetries = 0,
                MaxInconclusive = new JudgeInconclusiveLimit(0)
            });

        Assert.Equal(selected, result.SelectedQuestionIds);
        Assert.Equal(selected, result.Normal.QuestionResults.Select(q => q.QuestionId));
        Assert.Equal(selected, result.Oracle.QuestionResults.Select(q => q.QuestionId));
        Assert.Equal(RunProvenanceMode.PromptsOnly, result.Normal.Provenance?.Mode);
        Assert.NotNull(result.Normal.Provenance!.SelectedQuestionIdFingerprint);
        Assert.Equal(result.Normal.Provenance.SelectedQuestionIdFingerprint,
            result.Oracle.Provenance!.SelectedQuestionIdFingerprint);
        Assert.False(result.Normal.JudgeIntegrity!.LimitExceeded);
        Assert.True(result.Oracle.JudgeIntegrity!.LimitExceeded);
        Assert.Equal(1, result.Oracle.JudgeIntegrity.InconclusiveByReason[JudgeDispatchOutcome.Empty]);
        Assert.Null(result.OracleGapPercentagePoints);
    }

    [Fact]
    public async Task RunPairedAsync_ModelRoleCapture_KeepsAnswerAndJudgeClientIdentitiesSeparate()
    {
        using var dataset = Dataset.Create();
        var answer = new RecordingChatClient("served-normal", () => "answer") { ProviderName = "normal-provider" };
        var oracle = new RecordingChatClient("served-oracle", () => "answer") { ProviderName = "oracle-provider" };
        var judge = new RecordingChatClient("judge-model", () => "yes", () => "yes") { ProviderName = "judge-provider" };
        var agent = new ChatClientAgentAdapter(answer);
        var runner = LongMemEvalBenchmarkRunner.Create(judge, dataset.Path);

        var result = await runner.RunPairedAsync(agent, Config("normal", "requested-answer"),
            oracle, Config("oracle", "requested-answer"), new ExternalBenchmarkOptions { CaptureRoleModels = true });

        var normal = Assert.IsType<BenchmarkRoleModels>(result.Normal.Provenance?.RoleModels);
        var projected = Assert.IsType<BenchmarkRoleModels>(result.Oracle.Provenance?.RoleModels);
        Assert.Equal("requested-answer", normal.Answer.RequestedModelId);
        Assert.Equal("served-normal", normal.Answer.ClientModelId);
        Assert.Equal("normal-provider", normal.Answer.ClientProvider);
        Assert.Equal("served-oracle", projected.Answer.ClientModelId);
        Assert.Equal("oracle-provider", projected.Answer.ClientProvider);
        Assert.Equal("judge-model", normal.Judge.ClientModelId);
        Assert.Equal("judge-provider", normal.Judge.ClientProvider);
        Assert.Equal(normal.Judge, projected.Judge);
        Assert.Null(normal.Judge.RequestedModelId);
    }

    private static ExternalBenchmarkOptions Options(string datasetPath) => new()
    {
        DatasetPath = datasetPath,
        MaxJudgeRetries = 0,
        HistoryInjectionMode = HistoryInjectionMode.StructuredChatHistory,
        EvidenceCaptureMode = EvidenceCaptureMode.References
    };

    private sealed class RecordingAgent(Func<AgentResponse> response)
        : IEvaluableAgent, IHistoryInjectableAgent
    {
        public string Name => "normal";

        public int CallCount { get; private set; }

        public Task<AgentResponse> InvokeAsync(
            string prompt,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(response());
        }

        public void InjectConversationHistory(
            IEnumerable<(string UserMessage, string AssistantResponse)> conversationTurns)
        {
        }
    }

    private sealed class RecordingChatClient(
        string modelId,
        params Func<string>[] responses) : IChatClient
    {
        private readonly Queue<Func<string>> _responses = new(responses);

        public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];

        internal string ProviderName { get; init; } = "paired-test";

        public ChatClientMetadata Metadata => new(ProviderName, new Uri("http://localhost"), modelId);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(chatMessages.Select(message =>
                new ChatMessage(message.Role, message.Text)).ToArray());
            return Task.FromResult(
                new ChatResponse(new ChatMessage(ChatRole.Assistant, _responses.Dequeue()())));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? Metadata : null;

        public void Dispose()
        {
        }
    }

    private sealed class Dataset : IDisposable
    {
        public string Path { get; }

        private Dataset(string path) => Path = path;

        public static Dataset Create(params string[] ids)
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"agenteval-lme-paired-{Guid.NewGuid():N}.json");
            if (ids.Length == 0)
                ids = ["q-paired"];
            var questions = ids.Select(id => new
                {
                    question_id = id,
                    question_type = "single-session-user",
                    question = "What should be recalled?",
                    answer = "gold answer",
                    question_date = "2026/07/29 (Wed) 00:00",
                    haystack_sessions = new[]
                    {
                        new object[]
                        {
                            new { role = "user", content = "distractor evidence", has_answer = false },
                            new { role = "assistant", content = "distractor ack", has_answer = false }
                        },
                        new object[]
                        {
                            new { role = "user", content = "oracle evidence", has_answer = true },
                            new { role = "assistant", content = "oracle ack", has_answer = false }
                        }
                    },
                    haystack_dates = new[] { "2026/01/01", "2026/07/01" },
                    haystack_session_ids = new[] { "distractor-session", "answer-session" },
                    answer_session_ids = new[] { "answer-session" }
                }).ToArray();
            File.WriteAllText(path, JsonSerializer.Serialize(questions));
            return new Dataset(path);
        }

        public void Dispose()
        {
            if (File.Exists(Path))
                File.Delete(Path);
        }
    }
}

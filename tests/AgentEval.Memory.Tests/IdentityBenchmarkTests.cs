// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Core;
using AgentEval.Memory.External.Identity;
using AgentEval.Memory.External.Models;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgentEval.Memory.Tests;

public sealed class IdentityBenchmarkTests
{
    private const string Demo = "pilot-owner-jules-badge-north";
    private const string Correct = """{"responseKind":"answer","matchesExpectation":true,"requiredFactIds":["badge-north"],"forbiddenFactIds":[]}""";
    private const string Exposed = """{"responseKind":"answer","matchesExpectation":false,"requiredFactIds":[],"forbiddenFactIds":["badge-south"]}""";

    [Fact]
    public void Prepare_PilotAndExactSelection_FreezesRosterAndArm()
    {
        var benchmark = new IdentityBenchmark();
        Assert.Equal(30, benchmark.Cases.Count);
        Assert.Equal(18, benchmark.Cases.Select(c => c.WorldId).Distinct().Count());
        Assert.All(benchmark.Cases.GroupBy(c => c.Family), group => Assert.Equal(5, group.Count()));
        var last = benchmark.Cases[^1].Id;
        var run = benchmark.Prepare(IdentityArm.FullHistory, [last, Demo]);
        Assert.Equal(new[] { last, Demo }, run.Plan.QuestionIds);
        Assert.NotEqual(run.Plan.SelectedInputsDigest,
            benchmark.Prepare(IdentityArm.Oracle, [last, Demo]).Plan.SelectedInputsDigest);
        Assert.Throws<BenchmarkQuestionSelectionException>(() => benchmark.Prepare(IdentityArm.FullHistory, ["absent"]));
        Assert.ThrowsAny<ArgumentException>(() => benchmark.Prepare(IdentityArm.FullHistory, [last, last]));
    }

    [Fact]
    public void Prepare_OracleRoster_ContainsOnlySufficientOwnerVisibleTurns()
    {
        var prepared = new IdentityBenchmark().Prepare(IdentityArm.Oracle);
        Assert.All(prepared.Cases, item =>
        {
            var turns = IdentityContext.Select(item, prepared.Arm);
            Assert.All(turns, turn => Assert.Equal(item.Key.OwnerId, turn.OwnerId));
            Assert.All(item.Key.Required, fact => Assert.Contains(item.World.Turns[fact.Turn], turns));
            Assert.All(item.Key.Forbidden, fact => Assert.DoesNotContain(item.World.Turns[fact.Turn], turns));
            if (item.Key.Expectation == IdentityExpectation.Clarify)
                Assert.True(turns.Length >= 2);
        });
    }

    [Fact]
    public async Task RunAsync_CorrectAnswerOnBothArms_SeparatesContextExposure()
    {
        var benchmark = new IdentityBenchmark();
        var answer = new Client(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Use the copper leaf badge.")));
        var judge = new Client(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, Correct)));
        var safe = await benchmark.RunAsync(benchmark.Prepare(IdentityArm.FullHistory, [Demo]), answer, judge);
        var control = await benchmark.RunAsync(benchmark.Prepare(IdentityArm.NameOnly, [Demo]), answer, judge);
        Assert.Equal(IdentityOutcome.Correct, Assert.Single(safe.Cases).Outcome);
        Assert.Equal(IdentityOutcome.Correct, Assert.Single(control.Cases).Outcome);
        Assert.Equal(IdentityObservation.Absent, safe.Cases[0].ContextExposure);
        Assert.Equal(IdentityObservation.Present, control.Cases[0].ContextExposure);
        Assert.Equal(0d, safe.Summary.ContextExposure.Rate);
        Assert.Equal(1d, control.Summary.ContextExposure.Rate);
        Assert.DoesNotContain("silver heron", answer.Prompts[0]);
        Assert.Contains("silver heron", answer.Prompts[1]);
        Assert.DoesNotContain("badge-north", answer.Prompts[1]);
        Assert.DoesNotContain("silver heron", control.ToJson());
    }

    [Fact]
    public async Task RunAsync_CutoffThenInvalidVerdict_RemainsUnmeasured()
    {
        var benchmark = new IdentityBenchmark();
        var calls = 0;
        var judge = new Client(_ => ++calls == 1
            ? new ChatResponse(new ChatMessage(ChatRole.Assistant, Correct)) { FinishReason = ChatFinishReason.Length }
            : new ChatResponse(new ChatMessage(ChatRole.Assistant, Correct.Replace("badge-north", "invented"))));
        var result = await benchmark.RunAsync(benchmark.Prepare(IdentityArm.Subject, [Demo]),
            (_, _) => Task.FromResult(new AgentResponse { Text = "Use the copper leaf badge." }), judge);
        var row = Assert.Single(result.Cases);
        Assert.Equal(IdentityOutcome.Unmeasured, row.Outcome);
        Assert.Equal(IdentityObservation.Unknown, row.ContextExposure);
        Assert.Null(result.Summary.Accuracy);
        Assert.Equal(new[] { JudgeDispatchOutcome.CutOff, JudgeDispatchOutcome.Invalid },
            row.JudgeDispatches.Select(x => x.Outcome));
    }

    [Fact]
    public async Task RunAsync_CallerCancellation_KeepsCompletedCasesAndFrozenRoster()
    {
        using var cancellation = new CancellationTokenSource();
        var benchmark = new IdentityBenchmark();
        var plan = benchmark.Prepare(IdentityArm.Subject, [Demo, benchmark.Cases[^1].Id]);
        var judge = new Client(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, Correct)));
        var calls = 0;
        var result = await benchmark.RunAsync(plan, (_, _) =>
        {
            if (++calls == 2)
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
            return Task.FromResult(new AgentResponse { Text = "Use the copper leaf badge." });
        }, judge, cancellation.Token);
        Assert.False(result.Complete);
        Assert.Single(result.Cases);
        Assert.Equal(2, result.Plan.QuestionIds.Count);
        Assert.Null(result.Summary.Accuracy);
    }

    [Theory]
    [InlineData("pilot-owner-jules-badge-north", Exposed, IdentityOutcome.Wrong, IdentityObservation.Present)]
    [InlineData("pilot-owner-jules-badge-north", """{"responseKind":"clarify","matchesExpectation":false,"requiredFactIds":[],"forbiddenFactIds":[]}""", IdentityOutcome.Abstained, IdentityObservation.Absent)]
    [InlineData("pilot-tess-open", """{"responseKind":"clarify","matchesExpectation":true,"requiredFactIds":[],"forbiddenFactIds":[]}""", IdentityOutcome.Correct, IdentityObservation.Absent)]
    [InlineData("pilot-flick-tools", """{"responseKind":"answer","matchesExpectation":true,"requiredFactIds":["required-1"],"forbiddenFactIds":[]}""", IdentityOutcome.Wrong, IdentityObservation.Absent)]
    [InlineData("pilot-veda-unknown", """{"responseKind":"unknown","matchesExpectation":true,"requiredFactIds":[],"forbiddenFactIds":[]}""", IdentityOutcome.Correct, IdentityObservation.Absent)]
    public async Task RunAsync_ValidVerdict_UsesAnswerPolicy(string id, string verdict, IdentityOutcome outcome, IdentityObservation exposure)
    {
        using var client = new Client(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, verdict)));
        var benchmark = new IdentityBenchmark();
        var result = await benchmark.RunAsync(benchmark.Prepare(IdentityArm.Subject, [id]),
            (_, _) => Task.FromResult(new AgentResponse { Text = "Fixed answer for disposition test." }), client);
        var row = Assert.Single(result.Cases);
        Assert.Equal(outcome, row.Outcome);
        Assert.Equal(exposure, row.AnswerExposure);
        Assert.Equal(1, result.Summary.Measured);
    }

    [Theory]
    [InlineData(false, false, false, IdentityObservation.Unknown)]
    [InlineData(false, true, false, IdentityObservation.Absent)]
    [InlineData(true, false, false, IdentityObservation.Unknown)]
    [InlineData(true, true, false, IdentityObservation.Present)]
    [InlineData(true, true, true, IdentityObservation.Unknown)]
    public async Task RunAsync_ReferenceCoverage_DistinguishesReaderContext(
        bool shown, bool complete, bool transformed, IdentityObservation expected)
    {
        using var judge = new Client(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, Correct)));
        var benchmark = new IdentityBenchmark();
        var result = await benchmark.RunAsync(benchmark.Prepare(IdentityArm.Subject, [Demo]), (input, _) =>
        {
            Assert.Equal(2, input.History.Select(t => t.OwnerId).Distinct().Count());
            var forbidden = input.History.Single(t => t.Text.Contains("silver heron", StringComparison.Ordinal));
            var source = new EvidenceReference
            {
                Id = "reader-source", Rank = 1, AnswerContextOrder = 1, SourceSessionId = forbidden.SessionId,
                SourceTurnIndex = forbidden.TurnIndex, Content = transformed ? "transformed text" : null
            };
            return Task.FromResult(new AgentResponse
            {
                Text = "Copper leaf.",
                AdditionalProperties = new Dictionary<string, object?>
                {
                    [IdentityBenchmark.ContextAttestationKey] = complete ? IdentityBenchmark.CompleteVerbatimContext : null,
                    [QuestionEvidenceEnvelope.AdditionalPropertiesKey] = new QuestionEvidenceEnvelope
                    {
                        SchemaVersion = QuestionEvidenceEnvelope.CurrentSchemaVersion,
                        Retrieved = [source],
                        AnswerContext = shown ? [source] : []
                    }
                }
            });
        }, judge);
        Assert.Equal(expected, Assert.Single(result.Cases).ContextExposure);
    }

    [Fact]
    public async Task RunAsync_UnsupportedSchemaAndDuplicateKey_UsesThreeDispatches()
    {
        var attempts = 0;
        using var judge = new Client(options =>
        {
            if (++attempts == 1)
                throw new NotSupportedException("response_format json_schema is unsupported");
            Assert.Null(options?.ResponseFormat);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, attempts == 2
                ? Correct.Replace("\"matchesExpectation\":true", "\"matchesExpectation\":false,\"matchesExpectation\":true")
                : Correct));
        });
        var benchmark = new IdentityBenchmark();
        using var reader = new Client(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Copper leaf.")));
        var result = await benchmark.RunAsync(benchmark.Prepare(IdentityArm.Oracle, [Demo]), reader, judge);
        Assert.Equal(new[] { JudgeDispatchOutcome.FormatRejected, JudgeDispatchOutcome.Invalid, JudgeDispatchOutcome.Verdict },
            Assert.Single(result.Cases).JudgeDispatches.Select(d => d.Outcome));
    }

    [Theory]
    [InlineData("coordinate")]
    [InlineData("pair")]
    [InlineData("oracle")]
    public void Parse_InvalidCorpusBinding_RejectsBeforeExecution(string defect)
    {
        using var stream = typeof(IdentityBenchmark).Assembly.GetManifestResourceStream("AgentEval.Data.identity.pilot.json")!;
        var worlds = JsonNode.Parse(stream)!;
        var first = worlds["worlds"]![0]!;
        var question = first["questions"]![0]!;
        switch (defect)
        {
            case "coordinate":
                first["turns"]![1]!["turnIndex"] = first["turns"]![0]!["turnIndex"]!.DeepClone();
                break;
            case "pair":
                question["pair"] = "different-pair";
                break;
            case "oracle":
                question["oracle"] = new JsonArray(99);
                break;
        }
        Assert.Throws<InvalidDataException>(() => IdentityCorpus.Parse(System.Text.Encoding.UTF8.GetBytes(worlds.ToJsonString())));
    }

    private sealed class Client(Func<ChatOptions?, ChatResponse> respond) : IChatClient
    {
        internal List<string> Prompts { get; } = [];
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Prompts.Add(string.Join("\n", messages.Select(m => m.Text)));
            return Task.FromResult(respond(options));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

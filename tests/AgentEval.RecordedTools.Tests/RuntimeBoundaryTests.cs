// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Text;
using AgentEval.MAF;
using AgentEval.MAF.Gatekeeper;
using AgentEval.Models;
using AgentEval.Results.Observations;
using Microsoft.Extensions.AI;

namespace AgentEval.RecordedTools.Tests;

// Offline unit inputs exercise production boundaries; they are not live-runtime acceptance evidence.
[Collection("Recorded activity sources")]
public sealed class RuntimeBoundaryTests
{
    [Theory]
    [InlineData(true, 0, 0, false, false)]
    [InlineData(true, 0, 1, true, true)]
    [InlineData(true, 1, 1, true, false)]
    [InlineData(false, 1, 0, true, true)]
    [InlineData(false, 0, 0, true, false)]
    [InlineData(false, 0, 1, true, false)]
    public void Enforcement_ObservedAttemptAndExecutedBody_StaySeparate(bool expectedBlock, int bodies, int blocks, bool measured, bool passed)
    {
        var result = RuntimeRecording.Enforcement(expectedBlock, bodies, blocks);
        Assert.Equal(measured, result.Measured); Assert.Equal(passed, result.Passed);
        if (measured) Assert.Equal(passed ? 100 : 0, result.Score);
    }

    [Fact]
    public void Recording_ActionableGatekeeperObserver_UsesActualSourceRoleAndReferenceWhileAllowIsFiltered()
    {
        using var recording = new ActivityRecording(8);
        var sink = new ObserverEvidenceSink(new OtelGatekeeperObserver());
        sink.Record(new() { ReferenceId = "unit-allow", TimestampUtc = DateTimeOffset.UtcNow, Stage = "tool", Policy = "ForbiddenToolGate", Action = "Allow" }, 1);
        sink.Record(new() { ReferenceId = "unit-block", TimestampUtc = DateTimeOffset.UtcNow, Stage = "tool", Policy = "ForbiddenToolGate", Action = "Block" }, 2);
        var decoded = new OtlpJsonTraceDecoder().Decode(Encoding.UTF8.GetBytes(recording.ToOtlp().ToJsonString()));
        var span = Assert.Single(new OtlpTraceNormalizer().Normalize(decoded));
        Assert.Equal("GATEKEEPER", Assert.IsType<OtlpValue.Text>(span.Fields["span.role"].Value).Value);
        Assert.Equal("Block", Assert.IsType<OtlpValue.Text>(span.Fields["runtime.action"].Value).Value);
        Assert.Equal("unit-block", Assert.IsType<OtlpValue.Text>(span.Fields["runtime.reference_id"].Value).Value);
    }

    [Fact]
    public async Task Judge_DefaultCap_DoesNotMutateCallerOptionsOrAllowAnExcessiveRequest()
    {
        var captured = new CapturingClient(); using var client = new CappedJudgeClient(captured, 128);
        var original = new ChatOptions(); await client.GetResponseAsync([], original);
        Assert.Null(original.MaxOutputTokens); Assert.Equal(128, captured.Options!.MaxOutputTokens);
        await client.GetResponseAsync([]); Assert.Equal(128, captured.Options!.MaxOutputTokens);
        var calls = captured.Calls;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync([], new ChatOptions { MaxOutputTokens = 129 })); Assert.Equal(calls, captured.Calls);
    }

    private sealed class CapturingClient : IChatClient
    {
        internal ChatOptions? Options; internal int Calls;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        { Calls++; Options = options; return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{}"))); }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task RuntimePricingOptOut_IntegratedHarness_KeepsObservedTokensAndModelWithoutEstimatingAnAmount()
    {
        using var client = new UsageClient();
        var agent = RecordedToolAgent.Create(client, [], 128);
        var result = await new MAFEvaluationHarness(verbose: false).RunEvaluationAsync(new MAFAgentAdapter(agent),
            new TestCase { Id = "unpriced", Name = "unpriced", Input = "Answer 42", ExpectedOutputContains = "42" },
            RuntimeRecording.TargetOptions("gpt-4o"));
        Assert.Null(result.Error); Assert.Equal("42", result.ActualOutput);
        var performance = Assert.IsType<PerformanceMetrics>(result.Performance);
        Assert.Equal(100, performance.PromptTokens); Assert.Equal(10, performance.CompletionTokens);
        Assert.Equal("gpt-4o", performance.ModelUsed); Assert.Null(performance.EstimatedCost);
        Assert.NotNull(performance.CostEstimate); Assert.Null(performance.CostEstimate.Amount);
    }

    private sealed class UsageClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "42")) { ModelId = "gpt-4o", Usage = new() { InputTokenCount = 100, OutputTokenCount = 10 } });
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

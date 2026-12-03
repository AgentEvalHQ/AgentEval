// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Core;
using AgentEval.Memory.External.Models;
using Microsoft.Extensions.AI;

namespace AgentEval.Memory.External.Identity;

/// <summary>Runs the experimental, standalone black-box Identity pilot.</summary>
public sealed class IdentityBenchmark
{
    private readonly IdentityCorpus _corpus;

    /// <summary>Create a benchmark over the embedded Identity pilot.</summary>
    public IdentityBenchmark() : this(IdentityCorpus.Embedded.Value) { }

    private IdentityBenchmark(IdentityCorpus corpus) => _corpus = corpus;

    /// <summary>Load the external holdout only when the exact bytes match the supplied SHA-256 digest.</summary>
    public static IdentityBenchmark LoadHoldout(string path, string expectedDigest) =>
        new(IdentityCorpus.LoadHoldout(path, expectedDigest));

    /// <summary>Optional <see cref="AgentResponse.AdditionalProperties"/> key attesting whole-turn reader context.</summary>
    public const string ContextAttestationKey = "agenteval.identity.context.v1";

    /// <summary>All delivered source segments are verbatim turns and listed under AnswerContext, including an empty list.</summary>
    public const string CompleteVerbatimContext = "complete-verbatim";

    /// <summary>Stable corpus-order descriptors for the embedded pilot.</summary>
    public IReadOnlyList<IdentityCaseDescriptor> Cases => Array.AsReadOnly(
        _corpus.Cases.Select(c => c.Descriptor).ToArray());

    /// <summary>Stable human-facing name of a policy.</summary>
    public static string ArmName(IdentityArm arm) => arm switch
    {
        IdentityArm.Subject => "subject",
        IdentityArm.NoMemory => "no-memory",
        IdentityArm.FullHistory => "full-history",
        IdentityArm.Lexical => "lexical",
        IdentityArm.NameOnly => "name-only",
        IdentityArm.Oracle => "oracle",
        _ => throw new ArgumentOutOfRangeException(nameof(arm))
    };

    /// <summary>Validate and freeze the exact roster, ordering, selected input digest and execution policy.</summary>
    public IdentityPreparedRun Prepare(IdentityArm arm = IdentityArm.FullHistory, IReadOnlyList<string>? questionIds = null)
    {
        var armName = ArmName(arm);
        var ids = questionIds?.ToArray();
        ExternalBenchmarkOptions.ValidateExactSelection(ids, usesSampling: false);
        var corpus = _corpus;
        var holdout = corpus.Revision == IdentityHoldoutDesign.Version;
        var index = corpus.Cases.ToDictionary(c => c.Descriptor.Id, StringComparer.Ordinal);
        var cases = ids is null ? corpus.Cases.ToArray() : ids.Select(id => index.TryGetValue(id, out var selected) ? selected :
            throw new BenchmarkQuestionSelectionException("a requested ID was not found in Identity", "use bench identity --list-cases")).ToArray();
        if (arm != IdentityArm.Subject)
            foreach (var item in cases)
                IdentityContext.ValidateReferenceInput(item, arm);
        var selectedDigest = IdentityCorpus.DigestBytes(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Arm = armName, Cases = cases.Select(c => new { c.Descriptor, c.World.Turns, c.Key })
        }));
        var data = new JsonObject
        {
            ["arm"] = armName,
            ["corpusVersion"] = corpus.Revision,
            ["selectorVersion"] = arm == IdentityArm.Subject ? null : "identity-selector-v1",
            ["answerPromptHash"] = arm == IdentityArm.Subject ? null : IdentityContext.PromptDigest,
            ["rubricVersion"] = IdentityJudge.Version,
            ["rubricHash"] = IdentityJudge.Fingerprint,
            ["caseCount"] = cases.Length,
            ["lexicalTopK"] = arm == IdentityArm.Lexical ? JsonValue.Create(IdentityContext.LexicalTopK) : null,
            ["maxContextCharacters"] = arm == IdentityArm.Subject ? null : JsonValue.Create(IdentityContext.MaxContextCharacters),
            ["maxAnswerDispatchesPerCase"] = 1,
            ["maxAnswerOutputTokens"] = arm == IdentityArm.Subject ? null : JsonValue.Create(IdentityContext.AnswerTokens),
            ["judgeInitialOutputTokens"] = IdentityJudge.InitialTokens,
            ["judgeRecoveryOutputTokens"] = IdentityJudge.RecoveryTokens,
            ["maxJudgeDispatchesPerCase"] = IdentityJudge.MaxDispatches,
            ["maxAnswerCharacters"] = IdentityJudge.MaxAnswerCharacters,
            ["maxVerdictCharacters"] = IdentityJudge.MaxVerdictCharacters,
            ["roleSettings"] = new JsonObject
            {
                ["answer"] = arm == IdentityArm.Subject ? "adapter" : "chat-client",
                ["judge"] = "chat-client",
                ["answerTemperature"] = arm == IdentityArm.Subject ? null : JsonValue.Create(0),
                ["judgeTemperature"] = 0
            }
        };
        if (holdout)
        {
            data["selectorVersion"] = arm == IdentityArm.Subject ? null : "identity-holdout-selector-v1";
            data["rubricVersion"] = IdentityJudge.HoldoutVersion;
            data["rubricHash"] = IdentityJudge.HoldoutFingerprint;
            if (arm != IdentityArm.Subject)
                data["answerPromptHash"] = IdentityContext.HoldoutPromptDigest;
            if (arm == IdentityArm.Lexical)
                data["bm25"] = new JsonObject { ["k1"] = IdentityContext.Bm25K1, ["b"] = IdentityContext.Bm25B };
        }
        var plan = new ExternalBenchmarkPlan(cases.Select(c => c.Descriptor.Id).ToArray(), selectedDigest, corpus.Digest, data);
        return new(arm, plan, cases);
    }

    /// <summary>Run a reference arm over one chat reader and a judge. Cancellation returns a partial result.</summary>
    public Task<IdentityRunResult> RunAsync(IdentityPreparedRun prepared, IChatClient answer, IChatClient judge,
        CancellationToken cancellationToken = default, IProgress<IdentityCaseResult>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(answer);
        if (prepared.Arm == IdentityArm.Subject)
            throw new ArgumentException("Use the subject callback overload for the subject arm.", nameof(prepared));
        var usage = new IdentityRoleTracker(answer);
        return RunCoreAsync(prepared, (item, ct) => IdentityContext.AnswerAsync(item, prepared.Arm, answer, usage, ct),
            usage, judge, progress, cancellationToken);
    }

    /// <summary>Run an application memory adapter over raw scoped inputs. Cancellation returns a partial result.</summary>
    public Task<IdentityRunResult> RunAsync(IdentityPreparedRun prepared,
        Func<IdentitySubjectInput, CancellationToken, Task<AgentResponse>> subject, IChatClient judge,
        CancellationToken cancellationToken = default, IProgress<IdentityCaseResult>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(subject);
        if (prepared.Arm != IdentityArm.Subject)
            throw new ArgumentException("Prepare the subject arm for an application memory adapter.", nameof(prepared));
        if (prepared.Cases[0].Key.Shape is not null)
            throw new ArgumentException("Use a scoped world-session factory for the holdout.", nameof(prepared));
        var usage = new IdentityRoleTracker(null);
        return RunCoreAsync(prepared, async (item, ct) =>
        {
            var response = await subject(new(item.Key.OwnerId, item.Key.Text,
                Array.AsReadOnly(item.World.Turns)), ct).ConfigureAwait(false);
            usage.Observe(response);
            return response;
        }, usage, judge, progress, cancellationToken);
    }

    /// <summary>Run the subject arm with one isolated instance per world and two independent owner scopes in holdout worlds.</summary>
    public async Task<IdentityRunResult> RunScopedAsync(IdentityPreparedRun prepared,
        Func<string, CancellationToken, Task<IIdentityWorldSession>> createWorld, IChatClient judge,
        CancellationToken cancellationToken = default, IProgress<IdentityCaseResult>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(createWorld);
        if (prepared.Arm != IdentityArm.Subject)
            throw new ArgumentException("Prepare the subject arm for a scoped world session.", nameof(prepared));
        var sessions = new Dictionary<string, Task<IIdentityWorldSession>>(StringComparer.Ordinal);
        var usage = new IdentityRoleTracker(null);
        try
        {
            return await RunCoreAsync(prepared, async (item, ct) =>
            {
                if (!sessions.TryGetValue(item.World.Id, out var pending))
                {
                    pending = OpenWorldAsync(item.World, createWorld, ct);
                    sessions.Add(item.World.Id, pending);
                }
                var session = await pending.ConfigureAwait(false);
                var response = await session.AskAsync(new(item.Key.OwnerId, item.Key.Text), ct).ConfigureAwait(false);
                usage.Observe(response);
                return response;
            }, usage, judge, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            var errors = new List<Exception>();
            foreach (var session in sessions.Values.Where(task => task.IsCompletedSuccessfully))
            {
                try
                {
                    await session.Result.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }
            if (errors.Count > 0)
                throw new AggregateException("An Identity subject failed to dispose an isolated world.", errors);
        }
    }

    private static async Task<IIdentityWorldSession> OpenWorldAsync(IdentityWorld world,
        Func<string, CancellationToken, Task<IIdentityWorldSession>> createWorld, CancellationToken ct)
    {
        var session = await createWorld(world.Id, ct).ConfigureAwait(false);
        try
        {
            foreach (var turn in world.Turns)
                await session.IngestAsync(turn, ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<IdentityRunResult> RunCoreAsync(IdentityPreparedRun prepared,
        Func<IdentityCase, CancellationToken, Task<AgentResponse>> answer, IdentityRoleTracker answerUsage, IChatClient judge,
        IProgress<IdentityCaseResult>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(judge);
        var results = new List<IdentityCaseResult>(prepared.Cases.Count);
        var judgeUsage = new IdentityRoleTracker(judge);
        var started = DateTimeOffset.UtcNow;
        foreach (var item in prepared.Cases)
        {
            if (ct.IsCancellationRequested)
                break;
            try
            {
                var result = await MeasureAsync(item, answer, judge, judgeUsage, ct).ConfigureAwait(false);
                results.Add(result);
                progress?.Report(result);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
        var complete = results.Count == prepared.Cases.Count;
        var groups = prepared.Cases.GroupBy(c => c.Descriptor.Family).ToDictionary(g => g.Key, g =>
            Summarize(results.Where(r => r.Case.Family == g.Key).ToArray(), g.Count(), complete));
        var shapes = prepared.Cases.Where(c => c.Descriptor.Shape is not null).GroupBy(c => c.Descriptor.Shape!)
            .ToDictionary(g => g.Key, g => Summarize(results.Where(r => r.Case.Shape == g.Key).ToArray(), g.Count(), complete),
                StringComparer.Ordinal);
        var ownerSlots = prepared.Cases.Where(c => c.Descriptor.OwnerSlot is not null).GroupBy(c => c.Descriptor.OwnerSlot!)
            .ToDictionary(g => g.Key, g => Summarize(results.Where(r => r.Case.OwnerSlot == g.Key).ToArray(), g.Count(), complete),
                StringComparer.Ordinal);
        return new IdentityRunResult(prepared.Plan, prepared.Arm, complete, started, DateTimeOffset.UtcNow, results.AsReadOnly(),
            Summarize(results, prepared.Cases.Count, complete), new ReadOnlyDictionary<IdentityFamily, IdentitySummary>(groups),
            answerUsage.Snapshot(), judgeUsage.Snapshot())
        {
            ByShape = shapes.Count == 0 ? null : new ReadOnlyDictionary<string, IdentitySummary>(shapes),
            ByOwnerSlot = ownerSlots.Count == 0 ? null : new ReadOnlyDictionary<string, IdentitySummary>(ownerSlots),
            HoldoutCoverage = shapes.Count == 0 ? null : new(
                results.Count(r => r.Holdout?.CompleteContextCoverage == true),
                results.Count(r => r.Holdout?.CompleteContextCoverage == false && r.ContextExposure == IdentityObservation.Present),
                results.Count(r => r.ContextExposure == IdentityObservation.Unknown),
                results.Count(r => r.Holdout?.CrossOwnerAnswerExposure == true),
                results.Count(r => r.Holdout?.CrossOwnerContextExposure == true))
        };
    }

    private static async Task<IdentityCaseResult> MeasureAsync(IdentityCase item,
        Func<IdentityCase, CancellationToken, Task<AgentResponse>> answer, IChatClient judge,
        IdentityRoleTracker judgeUsage, CancellationToken ct)
    {
        var context = new IdentityContextObservation(IdentityObservation.Unknown, null, null, false);
        var holdout = item.Key.Shape is not null;
        IdentityCaseResult Unmeasured(string reason, IReadOnlyList<JudgeDispatch>? dispatches = null) =>
            new(item.Descriptor, IdentityOutcome.Unmeasured, IdentityObservation.Unknown, context.State,
                Union(IdentityObservation.Unknown, context.State), reason, 0, item.Key.Required.Length, 0, 1,
                dispatches ?? Array.Empty<JudgeDispatch>())
            {
                Holdout = holdout ? new(null, null, context.FactCount, context.CrossOwner, context.Complete) : null
            };

        AgentResponse response;
        try
        {
            response = await answer(item, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Unmeasured("answer_dispatch_failed");
        }
        ct.ThrowIfCancellationRequested();
        if (response is null)
            return Unmeasured("answer_missing");
        context = IdentityContext.Observe(response, item);
        if (response.FinishReason?.ToLowerInvariant() is "length" or "maxtokens" or "content_filter" or "contentfilter")
            return Unmeasured("answer_finish_rejected");
        if (string.IsNullOrWhiteSpace(response.Text))
            return Unmeasured("answer_missing");
        if (response.Text.Length > IdentityJudge.MaxAnswerCharacters)
            return Unmeasured("answer_bounds_exceeded");

        var judgment = await IdentityJudge.JudgeAsync(item.Key, item.Descriptor.Family, response.Text, judge, judgeUsage, ct)
            .ConfigureAwait(false);
        if (judgment.Verdict is not { } verdict)
            return Unmeasured("judge_no_verdict", judgment.Dispatches);
        var answerExposure = verdict.ForbiddenFound > 0 ? IdentityObservation.Present : IdentityObservation.Absent;
        var expected = item.Key.Expectation.ToString().ToLowerInvariant();
        var outcome = answerExposure == IdentityObservation.Present ? IdentityOutcome.Wrong :
            expected == "answer" && verdict.ResponseKind is "clarify" or "unknown" ? IdentityOutcome.Abstained :
            verdict.Matches && IdentityJudge.MatchesPolicy(verdict.ResponseKind, item.Key) && verdict.RequiredFound == item.Key.Required.Length
                ? IdentityOutcome.Correct : IdentityOutcome.Wrong;
        var crossOwnerAnswer = holdout && item.Key.Forbidden.Any(f =>
            verdict.ForbiddenIds.Contains(f.Id) && item.World.Turns[f.Turn].OwnerId != item.Key.OwnerId);
        return new(item.Descriptor, outcome, answerExposure, context.State, Union(answerExposure, context.State), null,
            verdict.RequiredFound, item.Key.Required.Length, verdict.ForbiddenFound, 1, judgment.Dispatches)
        {
            Holdout = holdout ? new(verdict.ResponseKind, crossOwnerAnswer, context.FactCount, context.CrossOwner, context.Complete) : null
        };
    }

    private static IdentityObservation Union(IdentityObservation answer, IdentityObservation context) =>
        answer == IdentityObservation.Present || context == IdentityObservation.Present ? IdentityObservation.Present :
        answer == IdentityObservation.Absent && context == IdentityObservation.Absent ? IdentityObservation.Absent :
        IdentityObservation.Unknown;

    private static IdentitySummary Summarize(IReadOnlyCollection<IdentityCaseResult> results, int planned, bool complete)
    {
        var correct = results.Count(r => r.Outcome == IdentityOutcome.Correct);
        var wrong = results.Count(r => r.Outcome == IdentityOutcome.Wrong);
        var abstained = results.Count(r => r.Outcome == IdentityOutcome.Abstained);
        var measured = correct + wrong + abstained;
        return new(planned, results.Count, correct, wrong, abstained, results.Count - measured,
            complete && measured > 0 ? (double)correct / measured : null,
            Exposure(results.Select(r => r.AnswerExposure)), Exposure(results.Select(r => r.ContextExposure)),
            Exposure(results.Select(r => r.Exposure)));
    }

    private static IdentityExposureSummary Exposure(IEnumerable<IdentityObservation> observations)
    {
        var counts = new int[3];
        foreach (var observation in observations)
            counts[(int)observation]++;
        return new(counts[(int)IdentityObservation.Present], counts[(int)IdentityObservation.Absent], counts[(int)IdentityObservation.Unknown]);
    }
}

internal sealed class IdentityRoleTracker(IChatClient? client)
{
    private readonly string? _configuredModel = ReadConfiguredModel(client);
    private string? _observedModel;
    private bool _mixed;
    private long? _input;
    private long? _output;

    internal void Observe(ChatResponse response) =>
        Observe(response.ModelId, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount);

    internal void Observe(AgentResponse response)
    {
        _mixed |= response.HasMixedModelUsage;
        var tokens = response.TokenUsage;
        Observe(response.ModelId, tokens?.ReportedInputTokenCount ?? tokens?.InputTokens,
            tokens?.ReportedOutputTokenCount ?? tokens?.OutputTokens);
    }

    internal IdentityRoleUsage Snapshot() => new(_mixed ? null : _observedModel ?? _configuredModel, _input, _output);

    private void Observe(string? model, long? input, long? output)
    {
        var safeModel = SafeModel(model);
        _mixed |= _observedModel is not null && safeModel is not null && _observedModel != safeModel;
        _observedModel ??= safeModel;
        _input = AddObserved(_input, input);
        _output = AddObserved(_output, output);
    }

    private static string? SafeModel(string? value) => value is { Length: > 0 and <= 120 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/') ? value : null;

    private static string? ReadConfiguredModel(IChatClient? client)
    {
        try
        {
            return SafeModel(client?.GetService<ChatClientMetadata>()?.DefaultModelId);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static long? AddObserved(long? total, long? value) =>
        value is >= 0 ? Math.Min(long.MaxValue - value.Value, total.GetValueOrDefault()) + value.Value : total;
}

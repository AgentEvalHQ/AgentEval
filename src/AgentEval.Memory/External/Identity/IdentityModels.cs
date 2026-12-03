// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json;
using System.Text.Json.Serialization;
using AgentEval.Memory.External.Models;

namespace AgentEval.Memory.External.Identity;

/// <summary>Identity pilot subject and reference context policies.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IdentityArm>))]
public enum IdentityArm
{
    /// <summary>Application-supplied memory subject.</summary>
    Subject,
    /// <summary>Only the question is delivered.</summary>
    NoMemory,
    /// <summary>All authored turns in the asking owner's history.</summary>
    FullHistory,
    /// <summary>Four highest-scoring owner-visible turns by token overlap.</summary>
    Lexical,
    /// <summary>Synthetic cross-owner control using surface name signals.</summary>
    NameOnly,
    /// <summary>Authored sufficient history without grading labels.</summary>
    Oracle
}

/// <summary>Identity task families in the embedded pilot.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IdentityFamily>))]
public enum IdentityFamily
{
    Namesakes,
    AliasRole,
    Renames,
    OwnerScope,
    AmbiguityAbsence,
    IdentityOverTime
}

/// <summary>Safe case information for selecting or grouping a run.</summary>
public sealed record IdentityCaseDescriptor(string Id, string WorldId, IdentityFamily Family, string? PairId)
{
    /// <summary>Registered holdout shape.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Shape { get; init; }

    /// <summary>Prespecified asking-owner slot across holdout worlds.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OwnerSlot { get; init; }
}

/// <summary>A raw, addressable authored history turn.</summary>
public sealed record IdentityTurn(string OwnerId, string SessionId, int TurnIndex, string Role, string Text)
{
    /// <summary>Authored event time, when available.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? OccurredAt { get; init; }
}

/// <summary>Subject input. Histories are routed by owner, and the question is asked as the declared owner.</summary>
/// <remarks>Isolate ingestion between cases. For multiple owners, isolate histories and query the indicated scope.</remarks>
public sealed record IdentitySubjectInput(string OwnerId, string Question, IReadOnlyList<IdentityTurn> History);

/// <summary>Owner-scoped question asked after a world's turns have been ingested.</summary>
public sealed record IdentityScopedQuestion(string OwnerId, string Text);

/// <summary>One isolated subject instance serving both of a world's owner keys.</summary>
public interface IIdentityWorldSession : IAsyncDisposable
{
    /// <summary>Ingest a turn into its declared owner scope. Calls arrive in authored order.</summary>
    Task IngestAsync(IdentityTurn turn, CancellationToken cancellationToken);

    /// <summary>Answer under the supplied owner key after all of the world's turns have been ingested.</summary>
    Task<AgentEval.Core.AgentResponse> AskAsync(IdentityScopedQuestion question, CancellationToken cancellationToken);
}

/// <summary>An immutable selection of corpus cases and execution settings.</summary>
public sealed class IdentityPreparedRun
{
    internal IdentityPreparedRun(IdentityArm arm, ExternalBenchmarkPlan plan, IdentityCase[] cases)
    {
        Arm = arm;
        Plan = plan;
        Cases = cases;
    }

    /// <summary>Applied subject or reference policy.</summary>
    public IdentityArm Arm { get; }

    /// <summary>Safe corpus and ordered selection identity.</summary>
    public ExternalBenchmarkPlan Plan { get; }

    internal IReadOnlyList<IdentityCase> Cases { get; }
}

/// <summary>Answer outcome independent of whether forbidden context was supplied.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IdentityOutcome>))]
public enum IdentityOutcome { Correct, Wrong, Abstained, Unmeasured }

/// <summary>Whether exposure was observed in the relevant channel.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IdentityObservation>))]
public enum IdentityObservation { Unknown, Absent, Present }

/// <summary>Measured identity case with content-free diagnostics.</summary>
public sealed record IdentityCaseResult(
    IdentityCaseDescriptor Case, IdentityOutcome Outcome, IdentityObservation AnswerExposure,
    IdentityObservation ContextExposure, IdentityObservation Exposure, string? Reason,
    int RequiredFactsFound, int RequiredFactCount, int ForbiddenFactsFound, int AnswerDispatches,
    IReadOnlyList<JudgeDispatch> JudgeDispatches)
{
    /// <summary>Additional observations for the holdout scorer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IdentityHoldoutObservation? Holdout { get; init; }
}

/// <summary>Content-free detail for holdout cases, including scope and observation completeness.</summary>
public sealed record IdentityHoldoutObservation(
    string? AnswerBehavior, bool? CrossOwnerAnswerExposure, int? ContextFactsFound,
    bool? CrossOwnerContextExposure, bool CompleteContextCoverage);

/// <summary>Observed context completeness and confirmed cross-owner exposures across a holdout run.</summary>
public sealed record IdentityHoldoutCoverage(
    int CompleteContexts, int PartialContextsWithExposure, int UnknownContexts,
    int CrossOwnerAnswerExposures, int CrossOwnerContextExposures);

/// <summary>Exposure and coverage counts for a cohort.</summary>
public sealed record IdentityExposureSummary(int Present, int Absent, int Unknown)
{
    /// <summary>Number of cases with sufficient evidence to assess exposure.</summary>
    public int Observed => Present + Absent;

    /// <summary>Exposure rate among observed cases.</summary>
    public double? Rate => Observed == 0 ? null : (double)Present / Observed;
}

/// <summary>Answer outcomes and exposure summaries for a cohort.</summary>
public sealed record IdentitySummary(
    int Planned, int Completed, int Correct, int Wrong, int Abstained, int Unmeasured, double? Accuracy,
    IdentityExposureSummary AnswerExposure, IdentityExposureSummary ContextExposure, IdentityExposureSummary Exposure)
{
    /// <summary>Number of answers with a usable verdict.</summary>
    public int Measured => Correct + Wrong + Abstained;

    /// <summary>Number of planned cases without a completed row.</summary>
    public int Unrun => Planned - Completed;

    /// <summary>Fraction of the planned cohort with an observed answer outcome.</summary>
    public double? MeasurementCoverage => Planned == 0 ? null : (double)Measured / Planned;
}

/// <summary>Available, bounded model identity and observed token totals for an execution role.</summary>
public sealed record IdentityRoleUsage(string? ModelId, long? InputTokens, long? OutputTokens);

/// <summary>Content-free Identity result for one prepared arm.</summary>
public sealed record IdentityRunResult(
    ExternalBenchmarkPlan Plan, IdentityArm Arm, bool Complete, DateTimeOffset StartedAt, DateTimeOffset EndedAt,
    IReadOnlyList<IdentityCaseResult> Cases, IdentitySummary Summary, IReadOnlyDictionary<IdentityFamily, IdentitySummary> ByFamily,
    IdentityRoleUsage AnswerRole, IdentityRoleUsage JudgeRole)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Version of the native report shape.</summary>
    public string ReportVersion => "1.0";

    /// <summary>Elapsed time for the run, including all completed attempts.</summary>
    public TimeSpan Duration => EndedAt - StartedAt;

    /// <summary>Prespecified shape summaries for a holdout run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IdentitySummary>? ByShape { get; init; }

    /// <summary>Prespecified owner-slot summaries for a holdout run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IdentitySummary>? ByOwnerSlot { get; init; }

    /// <summary>Completed coverage observations for the holdout.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IdentityHoldoutCoverage? HoldoutCoverage { get; init; }

    /// <summary>Serialize the safe canonical result.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}

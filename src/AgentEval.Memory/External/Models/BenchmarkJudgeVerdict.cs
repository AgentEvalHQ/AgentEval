// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json.Serialization;
using AgentEval.Memory.External.TypedMemEval;

namespace AgentEval.Memory.External.Models;

/// <summary>The parser contract used at the judge boundary.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BenchmarkJudgeContract>))]
public enum BenchmarkJudgeContract
{
    /// <summary>LongMemEval's binary text response.</summary>
    LongMemEvalText,
    /// <summary>LongMemEval's binary JSON response.</summary>
    LongMemEvalJson,
    /// <summary>TypedMemEval's typed JSON response.</summary>
    TypedMemEvalJson
}

/// <summary>Disposition of the terminal judge response or computed combination.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BenchmarkVerdictState>))]
public enum BenchmarkVerdictState
{
    /// <summary>The benchmark parser accepted a terminal outcome.</summary>
    Parsed,
    /// <summary>The supplied response did not produce a usable outcome.</summary>
    Rejected,
    /// <summary>The provider reported a failure before the judge could parse a response.</summary>
    Unavailable,
    /// <summary>The benchmark combined independently judged predicates in code.</summary>
    Aggregated
}

/// <summary>Allowlisted discriminator branches emitted by applicable typed rubrics.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BenchmarkJudgeBranch>))]
public enum BenchmarkJudgeBranch { Value, Occurrence, Ordering, Presence, Absence, Uncertainty }

/// <summary>Closed diagnostics for the final verdict on a decomposed predicate.</summary>
/// <remarks>The index also identifies the associated <see cref="JudgeDispatch"/> observations, when enabled.</remarks>
public sealed record BenchmarkPredicateVerdict(
    int Index, BenchmarkVerdictState State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Correct,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason);

/// <summary>Content-free projection of the result used by a memory benchmark's existing judge parser.</summary>
/// <remarks>Observations describe the terminal attempt. Use <see cref="JudgeDispatch"/> for attempt history.
/// Optional typed diagnostics are specific to the selected rubric and only appear when recognized.</remarks>
public sealed record BenchmarkJudgeVerdict(BenchmarkJudgeContract Contract, BenchmarkVerdictState State)
{
    /// <summary>The version of this projection.</summary>
    public string Version => "1.0";

    /// <summary>AgentEval-owned code for the terminal failure or inconclusive combination.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    /// <summary>The observed or combined binary verdict, where available.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Correct { get; init; }

    /// <summary>The outcome recognized by the TypedMemEval parser.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TypedMemEvalOutcome? TypedOutcome { get; init; }

    /// <summary>The AgentEval typed-rubric identifier, when applicable.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Rubric { get; init; }

    /// <summary>Recognized branch of the applicable typed rubric.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BenchmarkJudgeBranch? Branch { get; init; }

    /// <summary>Whether a forgetting answer asserted a stale value as current.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? StaleValueAsserted { get; init; }

    /// <summary>Whether a forgetting answer asserted that the fact is no longer known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ClaimedNoLongerKnown { get; init; }

    /// <summary>Validated count of correctly ordered pairs for list-order questions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OrderedPairsCorrect { get; init; }

    /// <summary>Validated count of all considered pairs for list-order questions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OrderedPairsTotal { get; init; }

    /// <summary>The combination rule used for decomposed questions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PredicateCombinationRule? CombinationRule { get; init; }

    /// <summary>Terminal decisions in predicate order. Predicate text stays outside this projection.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BenchmarkPredicateVerdict>? Predicates { get; init; }
}

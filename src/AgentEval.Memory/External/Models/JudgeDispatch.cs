// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Net;
using System.Net.Http;
using System.Text.Json.Serialization;

namespace AgentEval.Memory.External.Models;

/// <summary>Content-free observation of one judge client dispatch.</summary>
/// <param name="Attempt">One-based logical attempt within a whole question or one predicate.</param>
/// <param name="MaxOutputTokens">Output-token budget sent with this dispatch.</param>
/// <param name="Outcome">How this dispatch concluded.</param>
/// <param name="PredicateIndex">Zero-based predicate index when judging a decomposed question.</param>
public sealed record JudgeDispatch(
    int Attempt,
    int MaxOutputTokens,
    JudgeDispatchOutcome Outcome,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PredicateIndex = null);

/// <summary>Outcome of an individual judge dispatch. A later dispatch may recover it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JudgeDispatchOutcome>))]
public enum JudgeDispatchOutcome
{
    /// <summary>A usable judge verdict was returned.</summary>
    Verdict,

    /// <summary>The provider reported a length finish.</summary>
    CutOff,

    /// <summary>The provider response contained no verdict text.</summary>
    Empty,

    /// <summary>The response did not satisfy the judge verdict protocol.</summary>
    Invalid,

    /// <summary>The provider reported content filtering.</summary>
    ContentFiltered,

    /// <summary>The dispatch timed out.</summary>
    Timeout,

    /// <summary>The dispatch was rate limited.</summary>
    RateLimited,

    /// <summary>The dispatch failed with another provider error.</summary>
    ProviderError,

    /// <summary>The provider rejected the response format and the judge tried another format.</summary>
    FormatRejected
}

internal static class JudgeDispatchOutcomes
{
    internal static JudgeDispatchOutcome FromVerdictFailureCode(string? safeFailureCode) => safeFailureCode switch
    {
        null => JudgeDispatchOutcome.Verdict,
        "invalid_finish_reason" => JudgeDispatchOutcome.CutOff,
        "empty_response" => JudgeDispatchOutcome.Empty,
        "content_filtered" => JudgeDispatchOutcome.ContentFiltered,
        _ => JudgeDispatchOutcome.Invalid
    };

    internal static JudgeDispatchOutcome FromProviderException(Exception exception) => exception switch
    {
        TimeoutException or OperationCanceledException => JudgeDispatchOutcome.Timeout,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => JudgeDispatchOutcome.RateLimited,
        _ => JudgeDispatchOutcome.ProviderError
    };
}

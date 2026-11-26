// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

namespace AgentEval.Results.Observations;

/// <summary>
/// Producer-declared presentation granularity, independent of span role, parent depth and evaluation outcome.
/// An absent or invalid declaration has no level; it must never default to <see cref="OtlpSpanDetailLevel.Turn"/>.
/// </summary>
public enum OtlpSpanDetailLevel
{
    /// <summary>L0: a producer-owned logical turn, not an inferred turn index.</summary>
    Turn = 0,
    /// <summary>L1: an agent or declared execution phase.</summary>
    Agent = 1,
    /// <summary>L2: a component, tool or recall boundary.</summary>
    Component = 2,
    /// <summary>L3: an individual operation.</summary>
    Operation = 3,
    /// <summary>L4: a query or database boundary.</summary>
    Query = 4
}

/// <summary>Versioned structural metadata for an explicitly declared span detail level.</summary>
public static class OtlpSpanDetailLevels
{
    /// <summary>Per-span OTLP attribute. Its value is an integer from zero through four.</summary>
    public const string AttributeName = "agenteval.span.detail_level";
    /// <summary>Canonical normalized field, with ordinary Missing/Present/Invalid/Conflict semantics.</summary>
    public const string FieldName = "detail.level";
    /// <summary>Declaration semantics version; this does not assert a producer's conformance or trust.</summary>
    public const string Profile = "agenteval-span-detail/1";
}

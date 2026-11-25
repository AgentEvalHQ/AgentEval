// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

namespace AgentEval.Comparison;

/// <summary>A measured estimate and its interval, or an explicit reason why uncertainty is not established.</summary>
public sealed record UncertaintyEstimate(double? Value, int N, ConfidenceInterval? Interval, string Method, string? NotEstablishedReason);
/// <summary>Candidate minus baseline, with both denominators. An interval is not a proof of the sampling assumptions.</summary>
public sealed record UncertaintyDifference(double? Value, int BaselineN, int CandidateN, ConfidenceInterval? Interval,
    string Method, string? NotEstablishedReason)
{
    /// <summary>A description of this conditional interval, never an equivalence or automatic significance verdict.</summary>
    public string Resolution => Interval is null ? "not-established"
        : Interval.Lower <= 0 && Interval.Upper >= 0 ? "interval-contains-zero" : "interval-excludes-zero";
}

/// <summary>Shared, deterministic uncertainty for recorded repeated observations. No trial pairing or independence is inferred.</summary>
/// <remarks>
/// Bounded-mean intervals use Hoeffding's inequality, conditional on independent observations within each arm.
/// Binomial intervals reuse the existing exact Clopper-Pearson implementation and assume Bernoulli sampling within each arm.
/// Difference intervals use a Bonferroni envelope of two 97.5% marginal intervals for at least nominal 95% joint coverage;
/// they do not require independence between the two arms. No multiplicity correction across cases is implied.
/// </remarks>
public interface IComparisonUncertaintyCalculator
{
    /// <summary>95% bounded-mean interval; missing bounds or fewer than two recorded scores retain typed absence.</summary>
    UncertaintyEstimate BoundedMean(IReadOnlyList<double> values, double? minimum, double? maximum);
    /// <summary>95% exact interval around a recorded passed-state rate. Zero observations do not become a zero rate.</summary>
    UncertaintyEstimate PassRate(int passed, int total);
    /// <summary>95% conservative candidate-minus-baseline interval for bounded means, with explicit recorded denominators.</summary>
    UncertaintyDifference BoundedMeanDifference(IReadOnlyList<double> baseline, IReadOnlyList<double> candidate, double? minimum, double? maximum);
    /// <summary>95% conservative candidate-minus-baseline passed-state rate interval; trial ordinals are never paired.</summary>
    UncertaintyDifference PassRateDifference(int baselinePassed, int baselineTotal, int candidatePassed, int candidateTotal);
}

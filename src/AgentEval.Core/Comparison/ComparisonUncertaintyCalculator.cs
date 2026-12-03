// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Evals.Meta;

namespace AgentEval.Comparison;

/// <summary>Reuses shared statistics/exact tests; provides bounded-mean and conservative two-arm interval composition.</summary>
public sealed class ComparisonUncertaintyCalculator(IStatisticsCalculator? statistics = null) : IComparisonUncertaintyCalculator
{
    private readonly IStatisticsCalculator _statistics = statistics ?? DefaultStatisticsCalculator.Instance;
    /// <summary>Finite calculation ceiling, also enforced by the selected-evidence query before constructing samples.</summary>
    public const int MaximumSamples = 20_000;
    /// <summary>Public default remains a declared 95% level; the two-arm envelope spends half the error budget per arm.</summary>
    public const double Level = 0.95;
    private const double MarginalLevel = 0.975;

    /// <inheritdoc />
    public UncertaintyEstimate BoundedMean(IReadOnlyList<double> values, double? minimum, double? maximum) =>
        Mean(values, minimum, maximum, Level);
    /// <inheritdoc />
    public UncertaintyEstimate PassRate(int passed, int total) => Rate(passed, total, Level);
    /// <inheritdoc />
    public UncertaintyDifference BoundedMeanDifference(IReadOnlyList<double> baseline, IReadOnlyList<double> candidate,
        double? minimum, double? maximum)
    {
        var a = Mean(baseline, minimum, maximum, MarginalLevel); var b = Mean(candidate, minimum, maximum, MarginalLevel);
        return Difference(a, b, "hoeffding-bonferroni-bounded-mean");
    }
    /// <inheritdoc />
    public UncertaintyDifference PassRateDifference(int baselinePassed, int baselineTotal, int candidatePassed, int candidateTotal) =>
        Difference(Rate(baselinePassed, baselineTotal, MarginalLevel), Rate(candidatePassed, candidateTotal, MarginalLevel),
            "clopper-pearson-bonferroni-pass-rate");

    private UncertaintyEstimate Mean(IReadOnlyList<double> values, double? minimum, double? maximum, double level)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count > MaximumSamples || values.Any(v => !double.IsFinite(v))) throw Invalid("scores exceed the calculation limit or are not finite");
        var value = _statistics.Mean(values);
        if (value is not null && !double.IsFinite(value.Value)) return new(null, values.Count, null, "hoeffding-bounded-mean", "non-finite-estimate");
        UncertaintyEstimate None(string reason) => new(value, values.Count, null, "hoeffding-bounded-mean", reason);
        if (values.Count < 2) return None(values.Count == 0 ? "no-recorded-scores" : "fewer-than-two-recorded-scores");
        if (minimum is not { } low || maximum is not { } high) return None("metric-bounds-not-recorded");
        if (!double.IsFinite(low) || !double.IsFinite(high) || low > high || !double.IsFinite(high - low)) return None("unsupported-metric-bounds");
        if (values.Any(v => v < low || v > high)) throw Invalid("recorded scores lie outside the declared metric bounds");
        // P(|mean - E(mean)| >= r) <= 2 exp(-2 n r^2 / range^2), for independent bounded observations.
        // A constant observed sample retains a nonzero radius unless the metric itself is declared constant.
        var radius = (high - low) * Math.Sqrt(Math.Log(2 / (1 - level)) / (2 * values.Count));
        return new(value, values.Count, new(Math.Max(low, value!.Value - radius), Math.Min(high, value.Value + radius), level),
            "hoeffding-bounded-mean", null);
    }
    private static UncertaintyEstimate Rate(int passed, int total, double level)
    {
        if (total is < 0 or > MaximumSamples || passed < 0 || passed > total) throw Invalid("invalid passed-state counts or calculation limit");
        if (total == 0) return new(null, 0, null, "clopper-pearson-pass-rate", "no-recorded-trials");
        var (low, high) = ExactTests.ClopperPearson(passed, total, 1 - level);
        return new((double)passed / total, total, new(low, high, level), "clopper-pearson-pass-rate", null);
    }
    private static UncertaintyDifference Difference(UncertaintyEstimate baseline, UncertaintyEstimate candidate, string method)
    {
        var point = candidate.Value - baseline.Value;
        if (point is not null && !double.IsFinite(point.Value)) point = null;
        if (baseline.Interval is not { } a || candidate.Interval is not { } b)
            return new(point, baseline.N, candidate.N, null, method,
                baseline.NotEstablishedReason is { } reason ? "baseline-" + reason : "candidate-" + candidate.NotEstablishedReason);
        return new(point, baseline.N, candidate.N, new(b.Lower - a.Upper, b.Upper - a.Lower, Level), method, null);
    }
    private static ArgumentException Invalid(string actual) => new("Expected: finite recorded observations and valid bounded counts. Actual: " + actual +
        ". Suggestions: retain missing-data states and respect the shared limits. Because: uncertainty cannot be computed from placeholders or unbounded input.");
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Comparison;
using AgentEval.Results.Adapters.Comparison;

namespace AgentEval.MissionControl.Core;

/// <summary>Exact selected rollup census. Missing recorded counts stay null; observed child paths never become repetitions.</summary>
public sealed record ComparisonTrialCensus(long? Recorded, long? Planned, int Observed, int NumericScores,
    int Passed, int Failed, IReadOnlyDictionary<string, int> States, bool Complete);
/// <summary>Conditional repeated-score and decisive passed-state estimates, with producer-reported uncertainty kept separate.</summary>
public sealed record ComparisonObservationUncertainty(string Source, ComparisonTrialCensus Census, string? ScoreAggregation,
    UncertaintyEstimate ScoreMean, UncertaintyEstimate PassRate, AefComparisonReportedInterval? ReportedInterval);
/// <summary>Candidate minus baseline for different quantities; neither interval is a significance or equivalence verdict.</summary>
public sealed record ComparisonCaseUncertainty(UncertaintyDifference ScoreDifference, UncertaintyDifference PassRateDifference);

public sealed partial class ComparisonQueryService
{
    private sealed record PreparedUncertainty(ComparisonObservationUncertainty Summary, double[] Scores,
        bool MeanReady, bool RateReady);

    private Dictionary<string, PreparedUncertainty> PrepareUncertainty(AefComparisonRun run, CancellationToken token)
    {
        var result = new Dictionary<string, PreparedUncertainty>(StringComparer.Ordinal);
        foreach (var scenario in run.Scenarios)
        {
            token.ThrowIfCancellationRequested();
            var provenance = run.Observations.GetValueOrDefault(scenario.Id);
            var population = run.TrialPopulations.GetValueOrDefault(scenario.Id);
            var metric = run.Metrics.GetValueOrDefault(scenario.Id);
            var rows = population?.Trials ?? [];
            var states = rows.GroupBy(t => t.State).OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var scores = rows.Where(t => t.Score is not null).Select(t => t.Score!.Value).ToArray();
            var passed = states.GetValueOrDefault("passed"); var failed = states.GetValueOrDefault("failed");
            string? populationReason = provenance?.Trials is null ? "repeat-count-not-recorded"
                : rows.Count != provenance.Trials ? "recorded-trial-population-incomplete"
                : population?.PlannedTrials is { } planned && planned != provenance.Trials ? "planned-trials-incomplete"
                : rows.Count == 0 ? "no-recorded-trials" : null;
            var census = new ComparisonTrialCensus(provenance?.Trials, population?.PlannedTrials, rows.Count, scores.Length,
                passed, failed, states, populationReason is null);
            var meanReason = populationReason
                ?? (population?.ScoreAggregation != "arithmetic-mean-of-measured-trials" ? "score-aggregation-not-established" : null)
                ?? (scores.Length != rows.Count ? "trial-scores-incomplete" : null)
                ?? (scenario.Score is null ? "selected-score-not-measured" : null);
            if (meanReason is null)
            {
                var mean = scores.Average();
                if (!double.IsFinite(mean) || Math.Abs(mean - scenario.Score!.Value) > 1e-12 * Math.Max(1, Math.Abs(mean)))
                    meanReason = "selected-score-differs-from-recorded-trial-mean";
            }
            if (meanReason is null && metric?.Minimum is { } low && metric.Maximum is { } high &&
                scores.Any(score => score < low || score > high)) meanReason = "score-outside-declared-metric-bounds";
            var meanReady = meanReason is null;
            var meanEstimate = meanReady ? _uncertainty.BoundedMean(scores, metric?.Minimum, metric?.Maximum)
                : new UncertaintyEstimate(null, scores.Length, null, "hoeffding-bounded-mean", meanReason);
            var rateReason = populationReason ?? (passed + failed != rows.Count ? "non-decisive-trial-states" : null);
            var rateReady = rateReason is null;
            var rateEstimate = rateReady ? _uncertainty.PassRate(passed, rows.Count)
                : new UncertaintyEstimate(null, rows.Count, null, "clopper-pearson-pass-rate", rateReason);
            result.Add(scenario.Id, new(new(population?.Source ?? "not-recorded", census, population?.ScoreAggregation, meanEstimate, rateEstimate, population?.ReportedInterval),
                scores, meanReady, rateReady));
        }
        return result;
    }

    private ComparisonCaseUncertainty Difference(PreparedUncertainty? baseline, PreparedUncertainty? candidate,
        AefComparisonMetric? metric, bool eligible, bool bothMeasured)
    {
        UncertaintyDifference None(bool score, string reason) => new(null,
            score ? baseline?.Summary.ScoreMean.N ?? 0 : baseline?.Summary.PassRate.N ?? 0,
            score ? candidate?.Summary.ScoreMean.N ?? 0 : candidate?.Summary.PassRate.N ?? 0,
            null, score ? "hoeffding-bonferroni-bounded-mean" : "clopper-pearson-bonferroni-pass-rate", reason);
        var refusal = !eligible ? "pair-not-comparable" : baseline is null || candidate is null ? "case-not-matched"
            : !bothMeasured ? "selected-score-not-measured" : null;
        if (refusal is not null) return new(None(true, refusal), None(false, refusal));
        var a = baseline!; var b = candidate!;
        var mean = !a.MeanReady ? None(true, "baseline-" + a.Summary.ScoreMean.NotEstablishedReason)
            : !b.MeanReady ? None(true, "candidate-" + b.Summary.ScoreMean.NotEstablishedReason)
            : _uncertainty.BoundedMeanDifference(a.Scores, b.Scores, metric?.Minimum, metric?.Maximum);
        var rate = !a.RateReady ? None(false, "baseline-" + a.Summary.PassRate.NotEstablishedReason)
            : !b.RateReady ? None(false, "candidate-" + b.Summary.PassRate.NotEstablishedReason)
            : _uncertainty.PassRateDifference(a.Summary.Census.Passed, a.Summary.Census.Observed, b.Summary.Census.Passed, b.Summary.Census.Observed);
        return new(mean, rate);
    }
}

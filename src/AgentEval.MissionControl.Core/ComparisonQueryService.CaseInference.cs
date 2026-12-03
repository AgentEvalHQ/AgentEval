// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Evals.Meta;
using AgentEval.Results.Adapters.Comparison;
using MetaObservation = AgentEval.Evals.Meta.Observation;

namespace AgentEval.MissionControl.Core;

/// <summary>Conditional exact sign test over matched case rollups of one metric meaning. Larger scores are oriented to benefit.</summary>
public sealed record ComparisonMatchedCaseInference(AefComparisonMetric Metric, int FamilySize, int MatchedCases,
    int MeasuredPairs, int NotMeasuredPairs, int NotApplicablePairs, int Wins, int Losses, int Ties,
    int InformativeN, double? PValue, double? AdjustedPValue, double MinimumAttainableP, string? NotEstablishedReason)
{
    /// <summary>Repetitions are collapsed by the producer before these selected case rollups enter the test.</summary>
    public string Unit => "matched-case-after-producer-rollup";
    /// <summary>Shared exact two-sided sign test, conditional on the stated sampling assumptions.</summary>
    public string Method => "exact-two-sided-sign-test";
    /// <summary>At this informative n, even an all-one-direction result cannot reach .05 before multiplicity correction.</summary>
    public bool UnderpoweredByConstruction => MinimumAttainableP > .05;
    /// <summary>Family-adjusted minimum attainable p, capped at one; displayed beside the actual adjusted p.</summary>
    public double MinimumAttainableAdjustedP => Math.Min(1, MinimumAttainableP * FamilySize);
}

public sealed partial class ComparisonQueryService
{
    private static IReadOnlyList<ComparisonMatchedCaseInference> CaseInference(IReadOnlyList<VerifiedComparisonCase> cases,
        bool eligible, CancellationToken token)
    {
        if (!eligible) return [];
        var groups = cases.Where(row => row.Baseline?.Metric is not null && row.Candidate is not null)
            .GroupBy(row => row.Baseline!.Metric!)
            .OrderBy(g => g.Key.Id, StringComparer.Ordinal).ThenBy(g => g.Key.Kind, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Direction, StringComparer.Ordinal).ThenBy(g => g.Key.Minimum).ThenBy(g => g.Key.Maximum)
            .ThenBy(g => g.Key.Unit, StringComparer.Ordinal).ToArray();
        var result = new List<ComparisonMatchedCaseInference>();
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            if (group.Key.Direction is not ("higher_better" or "lower_better"))
            {
                result.Add(new(group.Key, groups.Length, group.Count(), 0, group.Count(), 0, 0, 0, 0, 0, null, null, 1,
                    "metric-has-no-benefit-direction"));
                continue;
            }
            var comparer = new PairedEvalComparer(RepCollapse.Mean);
            foreach (var row in group)
            {
                Record(row.ScenarioId, "baseline", row.Baseline!);
                Record(row.ScenarioId, "candidate", row.Candidate!);
            }
            var paired = comparer.Compare("baseline", "candidate");
            double? p = paired.EffectiveN == 0 ? null : paired.PValue;
            result.Add(new(group.Key, groups.Length, group.Count(), paired.Census.Measured, paired.Census.NotMeasured,
                paired.Census.NotApplicable, paired.Wins, paired.Losses, paired.Ties, paired.EffectiveN, p,
                p is null ? null : Math.Min(1, p.Value * groups.Length), paired.MinimumAttainableP,
                p is null ? "no-informative-case-pairs" : null));

            void Record(string id, string arm, ComparisonCaseObservation observation)
            {
                // A recorded repeat rollup is usable only with its complete, explicitly identified mean.
                // A single selected scalar stays one case observation; it never becomes a trial sample.
                if (observation.Provenance?.State == "not_applicable") comparer.Record(MetaObservation.NotApplicable(id, arm));
                else if (observation.Value is not { } value || observation.Provenance?.Trials is not null &&
                    observation.Uncertainty?.ScoreMean.Value is null) comparer.Record(MetaObservation.NotMeasured(id, arm));
                else comparer.Record(MetaObservation.Measured(id, arm, group.Key.Direction == "lower_better" ? -value : value));
            }
        }
        return result;
    }
}

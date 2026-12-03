// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Output;

namespace AgentEval.MissionControl.Core;

/// <summary>A measured case whose sealed comparison axes allow an individual score difference.</summary>
public sealed record ComparisonSubsetCase(string ScenarioId, double Delta, ComparisonCaseUncertainty Uncertainty);

/// <summary>One excluded union case and stable reasons. The corresponding report case retains the exact axes.</summary>
public sealed record ComparisonSubsetExclusion(string ScenarioId, IReadOnlyList<string> Reasons);

/// <summary>
/// Case-level evidence from an explicit subset request. No aggregate, recommendation or whole-pair pass is inferred.
/// </summary>
public sealed record ComparisonSubset(string State, IReadOnlyList<ComparisonSubsetCase> Included,
    IReadOnlyList<ComparisonSubsetExclusion> Excluded);

public sealed partial class ComparisonQueryService
{
    private ComparisonSubset ProjectSubset(RunComparison comparison, IReadOnlyList<VerifiedComparisonCase> cases,
        IReadOnlyDictionary<string, ScenarioComparison> matched, IReadOnlyDictionary<string, PreparedUncertainty> baseline,
        IReadOnlyDictionary<string, PreparedUncertainty> candidate, CancellationToken token)
    {
        if (comparison.Verdict == ComparisonVerdict.Comparable)
            return new("whole-pair-comparable", [], []);

        var included = new List<ComparisonSubsetCase>();
        var excluded = new List<ComparisonSubsetExclusion>();
        foreach (var row in cases)
        {
            token.ThrowIfCancellationRequested();
            if (!matched.TryGetValue(row.ScenarioId, out var match))
            {
                excluded.Add(new(row.ScenarioId, [row.Baseline is null ? "baseline-case-absent" : "candidate-case-absent"]));
                continue;
            }

            var reasons = new List<string>();
            if (match.Blocking.Count != 0) reasons.Add("blocked-axes");
            if (comparison.Strict && match.Unpinned.Count != 0) reasons.Add("strict-unpinned-axes");
            if (!match.BothMeasured) reasons.Add("missing-score");
            else if (match.ScoreDelta is not { } delta || !double.IsFinite(delta)) reasons.Add("nonfinite-difference");
            if (reasons.Count != 0)
            {
                excluded.Add(new(row.ScenarioId, reasons.AsReadOnly()));
                continue;
            }

            included.Add(new(row.ScenarioId, match.ScoreDelta!.Value,
                Difference(baseline.GetValueOrDefault(row.ScenarioId), candidate.GetValueOrDefault(row.ScenarioId),
                    row.Baseline?.Metric, eligible: true, bothMeasured: true)));
        }

        return new(included.Count == 0 ? "no-eligible-cases" : "comparable-subset", included.AsReadOnly(), excluded.AsReadOnly());
    }
}

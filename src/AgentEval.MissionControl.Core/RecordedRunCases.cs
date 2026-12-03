// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Indexing;

namespace AgentEval.MissionControl.Core;

/// <summary>Recorded results and trials for a single exact case identifier.</summary>
public sealed record RecordedRunCase(string Id, IReadOnlyList<AefLineageResult> Results,
    IReadOnlyList<AefLineageResult> Trials, IReadOnlyList<AefLineageResult> Roots)
{
    /// <summary>The uniquely identified case result, if recorded.</summary>
    public AefLineageResult? Principal => Roots.Count == 1 ? Roots[0] : null;
}

/// <summary>Projects case groups consistently for single-run and cross-run inspection.</summary>
public static class RecordedRunCases
{
    /// <summary>Groups by the producer’s ordinal case IDs and recorded parent references.</summary>
    public static IReadOnlyList<RecordedRunCase> Group(VerifiedAefLineage graph) => graph.Results
        .Where(result => result.CaseId is not null)
        .GroupBy(result => result.CaseId!, StringComparer.Ordinal)
        .OrderBy(group => group.Key, StringComparer.Ordinal)
        .Select(group =>
        {
            var results = group.Where(result => result.Trial is null).OrderBy(result => result.Path, StringComparer.Ordinal)
                .ThenBy(result => result.ResultId, StringComparer.Ordinal).ToArray();
            var trials = group.Where(result => result.Trial is not null).OrderBy(result => result.Trial)
                .ThenBy(result => result.Path, StringComparer.Ordinal).ThenBy(result => result.ResultId, StringComparer.Ordinal).ToArray();
            var ids = results.Select(result => result.ResultId).ToHashSet(StringComparer.Ordinal);
            var roots = results.Where(result => result.ParentResultId is null || !ids.Contains(result.ParentResultId)).ToArray();
            return new RecordedRunCase(group.Key, results, trials, roots);
        }).ToArray();
}

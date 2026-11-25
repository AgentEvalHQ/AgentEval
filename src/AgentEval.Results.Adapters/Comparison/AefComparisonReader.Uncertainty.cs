// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using AgentEval.Results.Adapters.StoreV1;
using AgentEval.Results.Runs;

namespace AgentEval.Results.Adapters.Comparison;

/// <summary>One recorded trial at the selected rollup's exact case/path. Children are not extra repetitions.</summary>
public sealed record AefComparisonTrial(long Trial, string ResultId, string State, double? Score);
/// <summary>Producer-reported interval, kept separate from calculated uncertainty and explicit about its metric binding.</summary>
public sealed record AefComparisonReportedInterval(double Lower, double Upper, double Level, string? Method, bool SelectedMetricBound);
/// <summary>Recorded repeat facts for a selected comparison observation, without content, traces or guessed sample sizes.</summary>
public sealed record AefComparisonTrialPopulation(string Source, string? ScoreAggregation, long? PlannedTrials,
    IReadOnlyList<AefComparisonTrial> Trials, AefComparisonReportedInterval? ReportedInterval);

public sealed partial class AefComparisonReader
{
    private static IReadOnlyDictionary<string, AefComparisonTrialPopulation> TrialPopulations(
        IReadOnlyList<JsonObject> selected, AefRunDocuments documents)
    {
        var trials = documents.Results.Objects.Select(x => x.Value).Where(line => line["trial"] is not null)
            .ToLookup(line => (AefNode.String(line["caseId"]), AefNode.String(line["path"])));
        var populations = new Dictionary<string, AefComparisonTrialPopulation>(StringComparer.Ordinal);
        foreach (var line in selected)
        {
            var metadata = ComparisonMetadata(line);
            var metric = AefNode.String(metadata?["metric"]) ?? StoreV1Exporter.ScoreMetric;
            var id = AefNode.String(metadata?["id"]) ?? AefNode.String(line["caseId"])!;
            var source = line["resultId"] is null ? "benchmark-summary" : "results";
            if (metadata?["trialScoreAggregation"] is not null && AefNode.String(metadata["trialScoreAggregation"]) is null)
                throw Bad("trial score aggregation is not a string");
            var rows = line["trials"] is null ? [] : trials[(AefNode.String(line["caseId"]), AefNode.String(line["path"]))]
                .Select(trial => new AefComparisonTrial(RecordedCount(trial["trial"])!.Value, AefNode.String(trial["resultId"])!,
                    AefNode.String(trial["state"])!, Score(trial, metric)))
                .OrderBy(trial => trial.Trial).ToArray();
            var uncertainty = line["uncertainty"];
            if (uncertainty is not null && uncertainty is not JsonObject) throw Bad("reported uncertainty is not an object");
            var ci = (uncertainty as JsonObject)?["ci"];
            var scores = line["scores"] as JsonArray;
            AefComparisonReportedInterval? reported = null;
            if (ci is not null)
            {
                if (ci is not JsonObject interval || AefNode.Number(interval["low"]) is not { } low || !double.IsFinite(low)
                    || AefNode.Number(interval["high"]) is not { } high || !double.IsFinite(high) || low > high
                    || AefNode.Number(interval["level"]) is not { } level || !double.IsFinite(level) || level is <= 0 or >= 1
                    || interval["method"] is not null && AefNode.String(interval["method"]) is null)
                    throw Bad("reported uncertainty interval is malformed");
                reported = new(low, high, level, AefNode.String(interval["method"]),
                    scores?.Count == 1 && AefNode.String(scores[0]?["metric"]) == metric);
            }
            populations.Add(id, new(source, AefNode.String(metadata?["trialScoreAggregation"]),
                RecordedCount(documents.Run?["suite"]?["executionPolicy"]?["trialsPerCase"]), Array.AsReadOnly(rows), reported));
        }
        return populations;
    }
    private static double? Score(JsonObject line, string metric) =>
        AefNode.String(line["state"]) is "passed" or "failed" or "warn" or "scored" or "inconclusive"
            ? (line["scores"] as JsonArray)?.OfType<JsonObject>().Where(score => AefNode.String(score["metric"]) == metric)
                .Select(score => AefNode.Number(score["value"])).SingleOrDefault() : null;
}

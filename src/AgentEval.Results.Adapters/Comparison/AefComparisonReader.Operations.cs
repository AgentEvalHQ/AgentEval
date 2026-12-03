// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json.Nodes;
using AgentEval.Results.Runs;

namespace AgentEval.Results.Adapters.Comparison;

/// <summary>A complete observation or explicit absence. Coverage counts only recorded values in the stated population.</summary>
public sealed record AefComparisonOperationalMeasure(double? Value, long Recorded, long Population, string State);

/// <summary>Recorded result duration in milliseconds and producer-recorded agent-role cost in USD.</summary>
/// <param name="Basis">Single selected result or mean over its declared repeat population.</param>
/// <param name="DurationMs">Recorded result execution duration.</param>
/// <param name="AgentCostUsd">Sum within one result or mean of those sums across repetitions. May include producer estimates.</param>
public sealed record AefComparisonOperations(string Basis, AefComparisonOperationalMeasure DurationMs, AefComparisonOperationalMeasure AgentCostUsd);

public sealed partial class AefComparisonReader
{
    private static IReadOnlyDictionary<string, AefComparisonOperations> OperationsFor(IReadOnlyList<JsonObject> selected,
        ILookup<(string?, string?), JsonObject> trials, long? plannedTrials)
    {
        var result = new Dictionary<string, AefComparisonOperations>(StringComparer.Ordinal);
        foreach (var line in selected.Where(line => line["resultId"] is not null))
        {
            var caseId = AefNode.String(line["caseId"])!;
            var id = AefNode.String(ComparisonMetadata(line)?["id"]) ?? caseId;
            if (line["trials"] is null)
            {
                result.Add(id, new("selected-result", Measure([Duration(line)], 1), Measure([AgentCost(line)], 1)));
                continue;
            }
            var rows = trials[(caseId, AefNode.String(line["path"]))];
            var recorded = RecordedCount(line["trials"]?["n"]) ?? 0;
            var population = Math.Max(plannedTrials ?? 0, recorded);
            result.Add(id, new("repeat-mean", Measure(rows.Select(Duration), population), Measure(rows.Select(AgentCost), population)));
        }
        return result;
    }

    private static double? Duration(JsonObject line) => Nonnegative(line["durationMs"]);

    private static double? AgentCost(JsonObject line)
    {
        var amounts = AefNode.Objects(line["usage"]).Where(item => AefNode.String(item["role"]) == "agent")
            .Select(item => Nonnegative(item["costUsd"])).ToArray();
        if (amounts.Length == 0 || amounts.Any(amount => amount is null)) return null;
        var cost = AefSummaryCalculator.ExactSum(amounts.Select(amount => amount!.Value));
        return double.IsFinite(cost) ? cost : null;
    }

    private static double? Nonnegative(JsonNode? node) =>
        AefNode.Number(node) is >= 0 and var value && double.IsFinite(value) ? value : null;

    private static AefComparisonOperationalMeasure Measure(IEnumerable<double?> rows, long population)
    {
        var values = rows.OfType<double>().ToArray();
        if (values.Length == 0) return new(null, 0, population, "not-recorded");
        if (values.Length != population) return new(null, values.Length, population, "incomplete");
        var sum = AefSummaryCalculator.ExactSum(values);
        if (double.IsFinite(sum)) return new(sum / values.Length, values.Length, population, "recorded");
        var scale = values.Max();
        var boundedMean = Math.Min(1, AefSummaryCalculator.ExactSum(values.Select(value => value / scale)) / values.Length);
        return new(scale * boundedMean, values.Length, population, "recorded");
    }
}

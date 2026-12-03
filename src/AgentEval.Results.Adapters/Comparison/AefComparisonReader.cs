// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentEval.Output;
using AgentEval.Results.Adapters.StoreV1;
using AgentEval.Results.Adapters.Reading;
using AgentEval.Results.Runs;

namespace AgentEval.Results.Adapters.Comparison;

/// <summary>Verified, detached comparison inputs. Import custody is distinct from execution custody.</summary>
public sealed record AefComparisonRun(
    IReadOnlyList<ScenarioResult> Scenarios, string Integrity, string? RunHash, string Status, bool Imported,
    IReadOnlyDictionary<string, AefComparisonMetric> Metrics)
{
    /// <summary>Header fields supplied by the importer rather than recorded by the original execution.</summary>
    public IReadOnlyList<string> Asserted { get; init; } = [];

    /// <summary>The recorded abort reason, including unknown completion for partial legacy imports.</summary>
    public string? AbortReason { get; init; }

    /// <summary>Exact selected result links and recorded trial counts; benchmark summary observations may have no result ID.</summary>
    public IReadOnlyDictionary<string, AefComparisonObservation> Observations { get; init; } = new Dictionary<string, AefComparisonObservation>();
    /// <summary>Directly linked repeat samples and producer-reported intervals, read from the same verified snapshot.</summary>
    public IReadOnlyDictionary<string, AefComparisonTrialPopulation> TrialPopulations { get; init; } = new Dictionary<string, AefComparisonTrialPopulation>();
    /// <summary>Operational evidence for exactly the selected results. Benchmark summaries have no case operations.</summary>
    public IReadOnlyDictionary<string, AefComparisonOperations> Operations { get; init; } = new Dictionary<string, AefComparisonOperations>();

    /// <summary>Compares recorded scenario facts and the numeric meaning of each selected metric.</summary>
    public RunComparison CompareTo(AefComparisonRun candidate, bool strict = false)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var comparison = RunComparison.Of(Scenarios, candidate.Scenarios, strict);
        return comparison with
        {
            Scenarios = comparison.Scenarios.Select(s =>
            {
                Metrics.TryGetValue(s.ScenarioId, out var left);
                candidate.Metrics.TryGetValue(s.ScenarioId, out var right);
                var state = left is null || right is null ? ComparabilityAxisState.Unrecorded
                    : left == right ? ComparabilityAxisState.Match : ComparabilityAxisState.Mismatch;
                var axis = new ComparabilityAxis("metric", state,
                    left is null ? null : JsonSerializer.Serialize(left),
                    right is null ? null : JsonSerializer.Serialize(right),
                    "A score delta requires the same recorded metric identity, kind, direction, scale and unit.");
                var axes = new List<ComparabilityAxis>(s.Axes) { axis };
                var aRepeated = Observations.GetValueOrDefault(s.ScenarioId)?.Trials is not null;
                var bRepeated = candidate.Observations.GetValueOrDefault(s.ScenarioId)?.Trials is not null;
                if (aRepeated || bRepeated)
                {
                    var a = TrialPopulations.GetValueOrDefault(s.ScenarioId)?.ScoreAggregation;
                    var b = candidate.TrialPopulations.GetValueOrDefault(s.ScenarioId)?.ScoreAggregation;
                    var aggregation = a is null && b is null ? ComparabilityAxisState.Unpinned
                        : a is not null && b is not null && a == b ? ComparabilityAxisState.Match : ComparabilityAxisState.Mismatch;
                    axes.Add(new("trialScoreAggregation", aggregation, a, b,
                        "Repeated score deltas require the same recorded score aggregation; an absent aggregation is not inferred from the displayed scalar."));
                }
                return s with { Axes = axes };
            }).ToList(),
        };
    }
}

/// <summary>The numeric meaning of a selected AEF score; absent bounds denote the declared unbounded scale.</summary>
public sealed record AefComparisonMetric(string Id, string Kind, string Direction, double? Minimum, double? Maximum, string? Unit);

/// <summary>Sealed observation provenance. Null trials means no repeat count was recorded, not one independent sample.</summary>
public sealed record AefComparisonObservation(string CaseId, string? ResultId, string? Path, string State, long? Trials, long? PassedTrials);

/// <summary>Reads comparison observations from AEF evidence after protocol verification.</summary>
public interface IAefComparisonReader
{
    /// <summary>Reads an owned snapshot; refuses invalid evidence and never changes the source.</summary>
    AefComparisonRun Read(string directory);
}

/// <summary>One bounded AEF reading path for native evidence and converted legacy evidence.</summary>
public sealed partial class AefComparisonReader : IAefComparisonReader
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <inheritdoc />
    public AefComparisonRun Read(string directory)
    {
        using var run = AefVerifiedRun.Open(directory);
        var documents = run.Documents;
        var final = documents.Results.Objects.Select(x => x.Value).Where(x => x["trial"] is null).ToList();
        var benchmark = BenchmarkObservation(documents);
        List<JsonObject> selectedLines;
        if (benchmark is not null) selectedLines = [benchmark];
        else
        {
            var hasSelection = final.Any(x => (x["ext"] as JsonObject)?.ContainsKey(AefComparisonMetadata.Extension) == true);
            if (hasSelection) ValidateSelection(final, documents);
            var selected = hasSelection ? final.Where(x => ComparisonMetadata(x)?["selected"]?.GetValue<bool>() == true)
                : final.Where(x => x["parentResultId"] is null);
            selectedLines = selected.ToList();
        }
        var scenarios = selectedLines.Select(Project).ToList();
        if (scenarios.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != scenarios.Count)
            throw Bad("multiple final roots for one case; the comparison unit is ambiguous");
        if (scenarios.Count == 0) throw Bad("no final comparison results were recorded");
        var definitions = AefNode.Objects(documents.Metrics?["metrics"]).ToDictionary(m => (string)m["id"]!, StringComparer.Ordinal);
        var metrics = new Dictionary<string, AefComparisonMetric>(StringComparer.Ordinal);
        for (var i = 0; i < selectedLines.Count; i++)
        {
            var id = (string?)ComparisonMetadata(selectedLines[i])?["metric"] ?? StoreV1Exporter.ScoreMetric;
            if (!definitions.TryGetValue(id, out var metric)) throw Bad("comparison metric is not declared");
            var scale = metric["scale"] as JsonObject;
            metrics.Add(scenarios[i].Id, new(id, (string)metric["kind"]!, (string)metric["direction"]!,
                AefNode.Number(scale?["min"]), AefNode.Number(scale?["max"]), AefNode.String(metric["unit"])));
        }
        var trials = documents.Results.Objects.Select(entry => entry.Value).Where(line => line["trial"] is not null)
            .ToLookup(line => (AefNode.String(line["caseId"]), AefNode.String(line["path"])));
        var plannedTrials = RecordedCount(documents.Run?["suite"]?["executionPolicy"]?["trialsPerCase"]);
        return new(scenarios, run.Info.Integrity, run.Info.RunHash, run.Info.Status, run.Info.Imported, metrics)
        {
            TrialPopulations = TrialPopulations(selectedLines, trials, plannedTrials),
            Operations = OperationsFor(selectedLines, trials, plannedTrials),
            Asserted = run.Info.Asserted,
            AbortReason = run.Info.AbortReason,
            Observations = selectedLines.Select((line, i) => new KeyValuePair<string, AefComparisonObservation>(scenarios[i].Id,
                new((string)line["caseId"]!, (string?)line["resultId"], (string?)line["path"], (string)line["state"]!,
                    RecordedCount(line["trials"]?["n"]), RecordedCount(line["trials"]?["passed"]))))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
        };
    }

    private static long? RecordedCount(JsonNode? node)
    {
        if (node is null) return null;
        var value = AefNode.Number(node);
        if (value is null || value < 0 || value > 9007199254740991L || Math.Truncate(value.Value) != value)
            throw Bad("recorded trial count is not a nonnegative safe integer");
        return (long)value.Value;
    }

    private static ScenarioResult Project(JsonObject line)
    {
        var metadata = ComparisonMetadata(line);
        if (metadata is not null && metadata["version"]?.GetValue<int>() != 1)
            throw Bad("unsupported comparison metadata version");
        var id = (string?)metadata?["id"] ?? (string)line["caseId"]!;
        var state = (string)line["state"]!;
        var measured = state is "passed" or "failed" or "warn" or "scored" or "inconclusive";
        var legacy = (line["ext"] as JsonObject)?[StoreV1Exporter.ExtName] as JsonObject;
        ComparabilityFacts? facts = null;
        try
        {
            facts = (metadata?["facts"] ?? legacy?["comparability"])?.Deserialize<ComparabilityFacts>(Json);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        {
            throw Bad("unreadable recorded comparison facts", error);
        }
        // Typed AEF state and scores are authoritative. Extension placeholders must not revive an absent measurement.
        var metric = (string?)metadata?["metric"] ?? StoreV1Exporter.ScoreMetric;
        var score = measured ? (line["scores"] as JsonArray)?.OfType<JsonObject>()
            .SingleOrDefault(s => (string?)s["metric"] == metric)?["value"]?.GetValue<double>() : null;
        return new ScenarioResult(id, (string?)metadata?["name"] ?? (string?)legacy?["name"] ?? id, "", "", state == "passed", score,
            new Dictionary<string, double>(), [], null, null)
        {
            Comparability = facts,
            StimulusHash = (string?)metadata?["stimulusHash"] ?? (string?)legacy?["stimulusHash"],
            Measurement = measured ? null : state == "not_applicable" ? ScenarioMeasurement.NotApplicable : ScenarioMeasurement.NotMeasured,
        };
    }

    private static JsonObject? ComparisonMetadata(JsonObject line) =>
        (line["ext"] as JsonObject)?[AefComparisonMetadata.Extension] as JsonObject;

    private static void ValidateSelection(IReadOnlyList<JsonObject> lines, AefRunDocuments documents)
    {
        var metrics = AefNode.Objects(documents.Metrics?["metrics"]).Select(m => (string)m["id"]!).ToHashSet(StringComparer.Ordinal);
        foreach (var line in lines) ValidateObservation(line, metrics);

        // Selection is a partition of the final result tree. Each terminal result belongs to exactly one
        // selected observation (itself or an ancestor); selecting nothing or both parent and child is not a partition.
        var byId = lines.ToDictionary(x => (string)x["resultId"]!, StringComparer.Ordinal);
        var parents = lines.Select(x => (string?)x["parentResultId"]).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var leaf in lines.Where(x => !parents.Contains((string)x["resultId"]!)))
        {
            var selected = 0;
            JsonObject? current = leaf;
            while (current is not null)
            {
                if (ComparisonMetadata(current)!["selected"]!.GetValue<bool>()) selected++;
                current = (string?)current["parentResultId"] is { } parent ? byId[parent] : null;
            }
            if (selected != 1) throw Bad("comparison selection omits or overlaps recorded results");
        }
    }

    private static ComparabilityFacts ValidateObservation(JsonObject line, HashSet<string> metrics)
    {
        var metadata = ComparisonMetadata(line) ?? throw Bad("comparison metadata is missing or is not an object");
        if (metadata["version"] is not JsonValue version || !version.TryGetValue<int>(out var number) || number != 1)
            throw Bad("unsupported comparison metadata version");
        if (metadata["selected"] is not JsonValue selection || !selection.TryGetValue<bool>(out _))
            throw Bad("comparison selection is not a boolean");
        if (AefNode.String(metadata["id"]) is not { Length: > 0 } id || string.IsNullOrWhiteSpace(id))
            throw Bad("comparison identity is missing");
        if (AefNode.String(metadata["metric"]) is not { } metric || !metrics.Contains(metric))
            throw Bad("comparison metric is not declared");
        if (metadata["stimulusHash"] is not null && AefNode.String(metadata["stimulusHash"]) is null)
            throw Bad("comparison stimulus hash is not a string");
        if (metadata["name"] is not null && AefNode.String(metadata["name"]) is null)
            throw Bad("comparison name is not a string");
        ComparabilityFacts facts;
        try
        {
            facts = metadata["facts"]?.Deserialize<ComparabilityFacts>(Json) ?? throw Bad("comparison facts are missing");
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        {
            throw Bad("unreadable comparison facts", error);
        }
        if (facts.EvalKey != AefNode.String(line["evaluator"]?["id"]) ||
            facts.EvalVersion != AefNode.String(line["evaluator"]?["version"]))
            throw Bad("comparison evaluator identity differs from the recorded evaluator");
        var annotator = line["annotator"];
        if (!Enum.IsDefined(facts.EffectiveInstrumentKind) ||
            facts.Judge is not null && facts.EffectiveInstrumentKind != EvaluationInstrumentKind.Model ||
            facts.Judge?.RubricDigest is { } namedRubric && facts.RubricDigest is { } unnamedRubric && namedRubric != unnamedRubric)
            throw Bad("comparison instrument facts are inconsistent");
        if (AefNode.String(annotator?["kind"]) == "CODE" && facts.EffectiveInstrumentKind != EvaluationInstrumentKind.Deterministic ||
            AefNode.String(annotator?["kind"]) == "LLM" &&
            (facts.EffectiveInstrumentKind != EvaluationInstrumentKind.Model || facts.Judge?.ModelId != AefNode.String(annotator?["model"]) ||
             AefNode.String(annotator?["rubricDigest"]) is { } rubric && rubric != facts.EffectiveRubricDigest))
            throw Bad("comparison judge differs from the recorded annotator");
        return facts;
    }

    private static InvalidDataException Bad(string actual, Exception? inner = null) => new(
        $"Expected: valid AEF evidence with unambiguous comparison observations. Actual: {actual}. " +
        "Suggestions: verify the selected run and record its comparison facts. Because: invalid or missing evidence cannot establish a delta.", inner);
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AgentEval.Results;
using AgentEval.Results.Checkpoints;
using AgentEval.Results.Ingestion;
using AgentEval.Results.Json;
using AgentEval.Results.Requirements;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;
using AgentEval.Results.Writing;

namespace AgentEval.Indexing;

/// <summary>An explicit source for one lane, or a comparison baseline when Lane is null. Paths are host-resolved only.</summary>
public sealed record PlanningRunSelection(string SourceId, string? Lane, string Directory, string RunHash,
    string? IndexInstanceId = null, long? IndexGeneration = null);

/// <summary>Detached immutable planning bytes. The projected decision is explanatory, never a recorded approval.</summary>
public sealed class CheckpointPlanningBundle
{
    private readonly Dictionary<string, byte[]> _files;
    internal CheckpointPlanningBundle(IReadOnlyDictionary<string, byte[]> files)
    {
        _files = files.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal);
        var digests = new JsonObject();
        foreach (var file in _files.OrderBy(p => p.Key, StringComparer.Ordinal)) digests[file.Key] = Hash(file.Value);
        Fingerprint = Hash(AefJsonWriter.Compact(digests));
        CheckpointId = (string)Checkpoint()["checkpointId"]!;
    }
    /// <summary>The canonical checkpoint identity, independent of any filename.</summary>
    public string CheckpointId { get; }
    /// <summary>Digest binding all exact persisted inputs and generated documents.</summary>
    public string Fingerprint { get; }
    /// <summary>A detached canonical checkpoint document, still in planned state.</summary>
    public JsonObject Checkpoint() => AefJsonReader.ParseDocument(_files["checkpoint.json"]);
    /// <summary>A detached canonical run plan, or typed absence when there is no missing suite work.</summary>
    public JsonObject? Plan() => _files.TryGetValue("run-plan.json", out var bytes) ? AefJsonReader.ParseDocument(bytes) : null;
    /// <summary>All canonical missing-work plans, in explicit job order. Repeated suites use separate plans rather than an invalid duplicate suite.</summary>
    public IReadOnlyList<JsonObject> Plans() => _files.Where(p => p.Key == "run-plan.json" || p.Key.StartsWith("run-plan-", StringComparison.Ordinal))
        .OrderBy(p => p.Key == "run-plan.json" ? "0" : p.Key, StringComparer.Ordinal).Select(p => AefJsonReader.ParseDocument(p.Value)).ToArray();
    /// <summary>Detached lane/refusal/provenance report, including the explicitly labelled projected decision.</summary>
    public JsonObject Report() => AefJsonReader.ParseDocument(_files["preview.json"]);
    /// <summary>Detached original template, checkpoint, optional plan and preview bytes; no storage paths.</summary>
    public IReadOnlyDictionary<string, byte[]> Files() => _files.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal);
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

/// <summary>Reverifies finite explicit run snapshots and reuses canonical lane/decision functions to plan missing work.</summary>
public interface ICheckpointPlanningReader
{
    /// <summary>At most eight source selections, 64 lanes, 64 MiB captured bytes and 100,000 result/lane pairs. No writes or jobs.</summary>
    CheckpointPlanningBundle Preview(CheckpointTemplate template, CheckpointPlanningSubject subject, string checkpointId,
        string planId, RequirementCatalogue? catalogue, IReadOnlyList<PlanningRunSelection> selections, AefTime at,
        TrustPolicy? policy = null, CancellationToken cancellationToken = default, string? authorityDigest = null, string? templateId = null);
}

/// <summary>Owned-snapshot planning adapter. Missing, stale, failed and incomparable evidence stay distinct.</summary>
public sealed class CheckpointPlanningReader : ICheckpointPlanningReader
{
    /// <inheritdoc />
    public CheckpointPlanningBundle Preview(CheckpointTemplate template, CheckpointPlanningSubject subject, string checkpointId,
        string planId, RequirementCatalogue? catalogue, IReadOnlyList<PlanningRunSelection> selections, AefTime at,
        TrustPolicy? policy = null, CancellationToken cancellationToken = default, string? authorityDigest = null, string? templateId = null)
    {
        ArgumentNullException.ThrowIfNull(selections);
        cancellationToken.ThrowIfCancellationRequested();
        if (!at.IsValid || selections.Count > 8) throw new EvidenceIndexException("planning-limit-or-time");
        if (authorityDigest is not null && !ValidHash(authorityDigest)) throw new EvidenceIndexException("invalid-planning-authority");
        var artifact = CheckpointPlanBuilder.Build(template, subject, checkpointId, planId, catalogue);
        var checkpoint = artifact.Checkpoint(); var plan = artifact.Plan();
        var lanes = checkpoint["lanes"]!.AsArray().Cast<JsonObject>().ToArray();
        var names = lanes.Select(l => (string)l["lane"]!).ToHashSet(StringComparer.Ordinal);
        if (selections.Any(s => !ValidHash(s.SourceId) || !ValidHash(s.RunHash) || s.Lane is not null && !names.Contains(s.Lane)) ||
            selections.Select(s => (s.SourceId, s.Lane)).Distinct().Count() != selections.Count)
            throw new EvidenceIndexException("invalid-planning-selection");
        var snapshots = new List<AefReadSnapshot>();
        try
        {
            var runs = new Dictionary<string, AefStoredRun>(StringComparer.Ordinal); var stores = new List<AefRunStore>(); var sources = new JsonArray();
            long remaining = 64L << 20; long rows = 0;
            foreach (var selection in selections.DistinctBy(s => s.SourceId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (remaining <= 0) throw new EvidenceIndexException("planning-capture-limit");
                var snapshot = AefReadSnapshot.Capture(selection.Directory,
                    new AefStagingOptions { MaxBytes = remaining, MaxFileBytes = remaining }, cancellationToken);
                snapshots.Add(snapshot); remaining -= snapshot.Bytes;
                var store = AefRunStore.Open(snapshot.FullName, policy);
                if (store.Runs.Count != 1 || store.Runs[0].Directory != snapshot.FullName ||
                    store.Runs[0].RunHash.Value != selection.RunHash || !store.Runs[0].Intact)
                    throw new EvidenceIndexException("invalid-planning-evidence");
                var run = store.Runs[0]; rows += run.Documents.Results.Lines.Count;
                if (rows * lanes.Length > 100_000) throw new EvidenceIndexException("planning-row-limit");
                runs.Add(selection.SourceId, run); stores.Add(store);
                sources.Add(new JsonObject { ["sourceId"] = selection.SourceId, ["runId"] = run.RunId, ["runHash"] = selection.RunHash,
                    ["snapshotDigest"] = AefRunFinalizer.SnapshotDigest(AefRunFolder.Open(snapshot.FullName), cancellationToken),
                    ["subject"] = run.Run["subject"]?.DeepClone(), ["suite"] = run.Run["suite"]?.DeepClone(), ["producer"] = run.Run["producer"]?.DeepClone(),
                    ["deployment"] = run.Run["deployment"]?.DeepClone(), ["endedAt"] = run.ClosedAt,
                    ["indexInstanceId"] = selection.IndexInstanceId, ["indexGeneration"] = selection.IndexGeneration,
                    ["runStatus"] = run.Run["status"]?.DeepClone(), ["targetMode"] = run.Run["execution"]?["targetMode"]?.DeepClone() });
            }
            // A source repeated across lanes must retain its exact hash and location.
            if (selections.GroupBy(s => s.SourceId).Any(g => g.Select(s => (s.Directory, s.RunHash, s.IndexInstanceId, s.IndexGeneration)).Distinct().Count() != 1))
                throw new EvidenceIndexException("invalid-planning-selection");
            var storeAll = AefRunStore.Combine(stores); var reports = new JsonArray(); var inputs = new List<LaneInput>();
            var checkpointSubject = CheckpointSubject.Read(checkpoint); var missingSuites = new JsonArray();
            var additionalRuns = new List<JsonObject>();
            foreach (var lane in lanes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = (string)lane["lane"]!; var rule = LaneRule.Read(lane["rule"]);
                var suites = plan["suites"]!.AsArray().Cast<JsonObject>().Where(s => (string?)s["lane"] == name).ToArray();
                if (suites.Length == 0) throw Bad("lane '" + name + "' has no exact suite in the template");
                if (rule is EvidencePresentRule { Runs: > 8 }) throw new EvidenceIndexException("planning-run-count-limit");
                var refusals = new JsonArray(); var accepted = new List<AefStoredRun>();
                foreach (var selected in selections.Where(s => s.Lane == name))
                {
                    var run = runs[selected.SourceId]; var header = run.Run;
                    var reason = !LaneEvaluator.IsBound(run, checkpointSubject, rule.Suite) ? "subject-deployment-or-rule-suite-mismatch" :
                        (string?)header["subject"]?["version"] != subject.Version ? "superseded-version" :
                        !suites.Any(s => Matches(s, header["suite"])) ? "template-suite-mismatch" :
                        !LaneEvaluator.IsEligible(run, checkpointSubject, rule.Suite) ? "completed-live-evidence-required" :
                        AefTime.Parse(run.ClosedAt!) > at ? "future-capture" :
                        (string?)lane["freshness"] is { } freshness && AefTime.Parse(run.ClosedAt!).AddSeconds(AefDuration.Seconds(freshness)) < at ? "stale" : null;
                    if (reason is null && accepted.Any(r => r.RunId == run.RunId && r.RunHash.Value == run.RunHash.Value)) reason = "duplicate-run";
                    if (reason is not null) { refusals.Add(new JsonObject { ["sourceId"] = selected.SourceId, ["reason"] = reason }); continue; }
                    accepted.Add(run);
                    lane["runs"]!.AsArray().Add(new JsonObject
                    {
                        ["runId"] = run.RunId, ["runHash"] = selected.RunHash, ["origin"] = "adopted:" + selected.SourceId
                    });
                }
                var evaluation = LaneEvaluator.Evaluate(lane, checkpointSubject, storeAll, at.ToString());
                if (evaluation.ReadsUnknown) throw new EvidenceIndexException("planning-unverifiable-evidence");
                if (rule is ComparisonRule && accepted.Count > 1) throw Bad("comparison lane '" + name + "' needs exactly one candidate; select its baseline separately");
                inputs.Add(new(name, (bool)lane["blocking"]!, evaluation.Result?.ToEvidence(), (string?)lane["freshness"],
                    accepted.Select(r => r.RunHash.Value).Distinct(StringComparer.Ordinal).ToArray()));
                var absent = suites.Where(s => !accepted.Any(r => Matches(s, r.Run["suite"]))).ToArray();
                foreach (var suite in absent) missingSuites.Add(suite.DeepClone());
                if (rule is EvidencePresentRule present)
                    for (var i = 0; i < present.Runs - accepted.Count - absent.Length; i++) additionalRuns.Add(suites[i % suites.Length]);
                reports.Add(new JsonObject
                {
                    ["lane"] = name, ["ruleKind"] = rule.Kind, ["blocking"] = (bool)lane["blocking"]!,
                    ["ruleSource"] = template.ToJson()["ruleSources"]![name]!.DeepClone(),
                    ["freshness"] = lane["freshness"]?.DeepClone(), ["requirements"] = lane["requirements"]?.DeepClone(),
                    ["runs"] = lane["runs"]!.DeepClone(), ["refusals"] = refusals,
                    ["evidenceStatus"] = evaluation.Result is null ? "missing" : LaneResult.StatusName(evaluation.Result.Status),
                    ["subjectVersion"] = evaluation.Result?.SubjectVersion, ["oldestClosedAt"] = evaluation.Result?.OldestClosedAt,
                    ["axes"] = new JsonArray((evaluation.Result?.Axes ?? []).Select(a => (JsonNode?)a).ToArray()),
                    ["problems"] = new JsonArray(evaluation.Problems.Select(p => (JsonNode?)new JsonObject { ["path"] = p.Path, ["code"] = p.Code }).ToArray())
                });
            }
            // Suites without a named lane cannot be assigned evidence safely. Template validation reports this field explicitly.
            if (plan["suites"]!.AsArray().Any(s => (string?)s?["lane"] is null)) throw Bad("suites[].lane is required for planning");
            var jobs = new List<JsonArray> { missingSuites };
            foreach (var suite in additionalRuns)
            {
                var job = jobs.FirstOrDefault(j => !j.Cast<JsonObject>().Any(s => (string?)s["ref"] == (string?)suite["ref"] && (string?)s["version"] == (string?)suite["version"]));
                if (job is null) { if (jobs.Count >= 8) throw new EvidenceIndexException("planning-job-count-limit"); job = new JsonArray(); jobs.Add(job); }
                job.Add(suite.DeepClone());
            }
            jobs.RemoveAll(j => j.Count == 0);
            var projected = CheckpointDecisionJson.Write(CheckpointDecision.Decide(new(subject.Version, at, inputs)));
            var report = new JsonObject
            {
                ["schemaVersion"] = "1.0", ["kind"] = "checkpoint-planning-preview", ["evaluatedAt"] = at.ToString(),
                ["authorityDigest"] = authorityDigest, ["requestedPlanId"] = planId,
                ["requestedSubjectRef"] = subject.Ref, ["requestedVersion"] = subject.ResolvedFrom ?? subject.Version,
                ["templateId"] = templateId,
                ["selections"] = new JsonArray(selections.Select(s => (JsonNode?)new JsonObject
                {
                    ["sourceId"] = s.SourceId, ["lane"] = s.Lane, ["indexInstanceId"] = s.IndexInstanceId,
                    ["indexGeneration"] = s.IndexGeneration, ["runHash"] = s.RunHash
                }).ToArray()),
                ["templateDigest"] = template.Digest, ["catalogueDigest"] = catalogue?.Digest,
                ["policyDigest"] = RequirementEvidenceReader.PolicyDigest(policy), ["lanes"] = reports, ["sources"] = sources,
                ["projectedDecision"] = projected, ["decisionRecorded"] = false, ["approvalToSpend"] = false,
                ["captureLimitBytes"] = 64L << 20, ["selectionLimit"] = 8, ["jobLimit"] = 8, ["capturedBytes"] = (64L << 20) - remaining,
                ["planState"] = jobs.Count == 0 ? "no-missing-suite-work" : "missing-suite-work",
                ["planCount"] = jobs.Count, ["plannedRunCount"] = jobs.Sum(j => j.Count),
                ["baselineSources"] = new JsonArray(selections.Where(s => s.Lane is null).Select(s => (JsonNode?)new JsonObject
                    { ["sourceId"] = s.SourceId, ["runId"] = runs[s.SourceId].RunId, ["runHash"] = s.RunHash }).ToArray())
            };
            // Projected statuses do not mutate the canonical planned manifest or manufacture a decision input.
            foreach (var laneReport in reports.Cast<JsonObject>())
                laneReport["status"] = projected["lanes"]!.AsArray().First(l => (string?)l?["lane"] == (string?)laneReport["lane"])!["status"]!.DeepClone();
            Validate("checkpoint", checkpoint);
            var files = new Dictionary<string, byte[]> { ["template.json"] = template.ToBytes(),
                ["checkpoint.json"] = AefJsonWriter.Document(checkpoint, 1 << 20), ["preview.json"] = AefJsonWriter.Document(report, 1 << 20) };
            for (var i = 0; i < jobs.Count; i++)
            {
                var job = plan.DeepClone().AsObject(); job["suites"] = jobs[i]; job["planId"] = i == 0 ? planId : planId + "-" + (i + 1);
                Validate("run-plan", job); files[i == 0 ? "run-plan.json" : "run-plan-" + (i + 1) + ".json"] = AefJsonWriter.Document(job, 1 << 20);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new(files);
        }
        catch (AefStagingException error) { throw new EvidenceIndexException("snapshot-" + error.Code); }
        finally { foreach (var snapshot in snapshots) snapshot.Dispose(); }
    }

    private static bool Matches(JsonObject suite, JsonNode? actual) => (string?)suite["ref"] == (string?)actual?["ref"] &&
        (string?)suite["version"] == (string?)actual?["version"] &&
        (suite["digest"] is null || (string?)suite["digest"] == (string?)actual?["digest"]);
    private static bool ValidHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
    private static void Validate(string schema, JsonObject value)
    {
        if (Results.Schemas.AefSchemas.Writer.Validate(schema, value) is { } error) throw Bad(schema + ": " + error);
    }
    private static FormatException Bad(string actual) => new("Expected: exact lane-to-suite planning bindings. Actual: " + actual +
        ". Suggestions: configure each lane's exact suites. Because: planning cannot infer evidence identity.");
}

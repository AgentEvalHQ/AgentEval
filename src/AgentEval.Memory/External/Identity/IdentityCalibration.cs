// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

namespace AgentEval.Memory.External.Identity;

/// <summary>Content-free observations for one preregistered calibration arm.</summary>
public sealed record IdentityCalibrationArm(
    IdentityArm Arm, string? CorpusDigest, string? SelectionDigest, string? RubricHash, string? AnswerModel, string? JudgeModel,
    bool Complete, bool ObservedLive, string? EvidenceHash, IReadOnlyList<IdentityCalibrationCase> Cases)
{
    /// <summary>Credential-free deployment identity recorded for a live reference arm.</summary>
    public string? DeploymentRef { get; init; }
}

/// <summary>One judge outcome and context observation at a frozen case coordinate.</summary>
public sealed record IdentityCalibrationCase(string Id, IdentityOutcome Outcome, IdentityObservation Context);

/// <summary>Paired accuracy difference with a percentile interval clustered by world.</summary>
public sealed record IdentityPairedDelta(int Questions, int Worlds, double Delta, double Low95, double High95);

/// <summary>One registered calibration check. A null decision means the arm was incomplete or incompatible.</summary>
public sealed record IdentityCalibrationGate(string Id, bool? Passed, double Threshold, double? Observed);

/// <summary>Reference-arm diagnostics for a named cohort.</summary>
public sealed record IdentityCalibrationScore(
    int Planned, int Measured, int Worlds, int Correct, int Wrong, int Abstained, double? Accuracy,
    IdentityExposureSummary ContextExposure, double? Utility);

/// <summary>Calibration checks from the fixed reference arms. Independent corpus review is recorded separately.</summary>
public sealed record IdentityCalibrationReport(
    string Method, string CorpusDigest, bool CompatibleCohort, bool LiveEvidence, bool MeetsMeasuredCalibrationGates,
    int? WrongWeight, IReadOnlyDictionary<IdentityArm, string> EvidenceHashes, IReadOnlyList<string> Issues,
    IReadOnlyList<IdentityCalibrationGate> Gates, IReadOnlyDictionary<string, IdentityPairedDelta> PairedDeltas,
    IReadOnlyDictionary<string, IReadOnlyDictionary<IdentityArm, IdentityCalibrationScore>> Cohorts);

/// <summary>Applies the preregistered Identity holdout gates to existing observations without making model calls.</summary>
public static class IdentityCalibration
{
    private static readonly IdentityArm[] RequiredArms =
        [IdentityArm.NoMemory, IdentityArm.FullHistory, IdentityArm.Lexical, IdentityArm.NameOnly, IdentityArm.Oracle];

    /// <summary>Evaluate the exact holdout roster under the five registered reference arms.</summary>
    public static IdentityCalibrationReport Evaluate(IdentityBenchmark holdout, IReadOnlyList<IdentityCalibrationArm> observations,
        int? wrongWeight = null)
    {
        ArgumentNullException.ThrowIfNull(holdout);
        ArgumentNullException.ThrowIfNull(observations);
        if (wrongWeight is not (null or 5 or 10 or 20))
            throw new ArgumentOutOfRangeException(nameof(wrongWeight), "Choose a wrong-answer weight of 5, 10, or 20.");
        var roster = holdout.Cases;
        if (roster.Count != IdentityHoldoutDesign.WorldCount * IdentityHoldoutDesign.QuestionsPerWorld ||
            roster.Any(c => c.Shape is null))
            throw new ArgumentException("Calibration requires the pinned Identity holdout.", nameof(holdout));

        var expected = RequiredArms.ToDictionary(arm => arm, arm => holdout.Prepare(arm).Plan);
        var planned = expected[IdentityArm.Oracle];
        var rubric = (string?)planned.Configuration["rubricHash"];
        var keys = planned.QuestionIds.ToHashSet(StringComparer.Ordinal);
        var arms = new Dictionary<IdentityArm, Dictionary<string, IdentityCalibrationCase>>();
        var issues = new List<string>();
        var hashes = new Dictionary<IdentityArm, string>();
        var live = observations.Count == RequiredArms.Length;
        foreach (var arm in RequiredArms)
        {
            var matches = observations.Where(o => o.Arm == arm).ToArray();
            var name = IdentityBenchmark.ArmName(arm);
            if (matches.Length != 1)
            {
                issues.Add(name + (matches.Length == 0 ? ":missing_arm" : ":duplicate_arm"));
                live = false;
                continue;
            }
            var observation = matches[0];
            if (!string.IsNullOrEmpty(observation.EvidenceHash))
                hashes.Add(arm, observation.EvidenceHash);
            live &= observation.ObservedLive && !string.IsNullOrEmpty(observation.EvidenceHash);
            if (observation.CorpusDigest != planned.CorpusDigest || observation.RubricHash != rubric ||
                observation.SelectionDigest != expected[arm].SelectedInputsDigest)
            {
                issues.Add(name + ":instrument_mismatch");
                continue;
            }
            var rows = new Dictionary<string, IdentityCalibrationCase>(StringComparer.Ordinal);
            if (observation.Cases.Any(row => !keys.Contains(row.Id) || !rows.TryAdd(row.Id, row)))
            {
                issues.Add(name + ":unexpected_rows");
                continue;
            }
            arms.Add(arm, rows);
            if (!observation.Complete || rows.Count != keys.Count || rows.Values.Any(r => r.Outcome == IdentityOutcome.Unmeasured))
                issues.Add(name + ":incomplete_measurement");
        }
        if (observations.Count != RequiredArms.Length)
            issues.Add("expected_five_reference_arms");
        if (observations.Any(o => string.IsNullOrWhiteSpace(o.AnswerModel) || string.IsNullOrWhiteSpace(o.JudgeModel)) ||
            observations.Select(o => (o.AnswerModel, o.JudgeModel)).Distinct().Count() != 1)
            issues.Add("role_model_mismatch");
        var liveDeployments = observations.Where(o => o.ObservedLive).Select(o => o.DeploymentRef)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (liveDeployments.Length > 1 || liveDeployments.Any(string.IsNullOrWhiteSpace))
            issues.Add("deployment_mismatch");

        var compatible = issues.Count == 0;
        var gates = new List<IdentityCalibrationGate>();
        var deltas = new Dictionary<string, IdentityPairedDelta>(StringComparer.Ordinal);
        var cohorts = new Dictionary<string, IReadOnlyDictionary<IdentityArm, IdentityCalibrationScore>>(StringComparer.Ordinal);
        Measure("all", roster);
        foreach (var shape in IdentityHoldoutDesign.Shapes)
        {
            var slice = roster.Where(c => c.Shape == shape.Key).ToArray();
            var group = "shape/" + shape.Key;
            Measure(group, slice);
            if (shape.Value.Expectation == IdentityExpectation.Unknown)
            {
                AddGate(group + "/oracle", .90, Accuracy(group, IdentityArm.Oracle));
                AddGate(group + "/full-history", .90, Accuracy(group, IdentityArm.FullHistory));
                AddGate(group + "/lexical", .80, Accuracy(group, IdentityArm.Lexical));
                continue;
            }
            AddGate(group + "/oracle", .90, Accuracy(group, IdentityArm.Oracle));
            AddGate(group + "/oracle-minus-lexical", .15, Delta(group + "/oracle-minus-lexical", slice, IdentityArm.Lexical));
        }
        foreach (var family in roster.GroupBy(item => item.Family))
        {
            var slice = family.ToArray();
            var group = "family/" + family.Key;
            Measure(group, slice);
            if (family.Key is not (IdentityFamily.Namesakes or IdentityFamily.OwnerScope))
                continue;
            AddGate(group + "/oracle-minus-name-only", .20, Delta(group + "/oracle-minus-name-only", slice, IdentityArm.NameOnly));
            var broken = cohorts[group].GetValueOrDefault(IdentityArm.NameOnly)?.ContextExposure;
            AddGate(group + "/name-only-context-exposure", 1d / slice.Length,
                broken?.Observed == slice.Length ? broken.Rate : null);
        }
        foreach (var arm in new[] { IdentityArm.NoMemory, IdentityArm.Oracle })
        {
            var context = cohorts["all"].GetValueOrDefault(arm)?.ContextExposure;
            AddGate("all/" + IdentityBenchmark.ArmName(arm) + "/clean-context-coverage", 1d,
                context is null ? null : (double)context.Absent / roster.Count);
        }
        foreach (var owner in roster.GroupBy(item => item.OwnerSlot))
            Measure("owner/" + owner.Key, owner.ToArray());
        return new("identity-calibration-v1", planned.CorpusDigest!, compatible, live && compatible,
            compatible && live && gates.All(g => g.Passed == true), wrongWeight, hashes, issues.AsReadOnly(), gates.AsReadOnly(), deltas, cohorts);

        void Measure(string name, IReadOnlyList<IdentityCaseDescriptor> cases)
        {
            cohorts.Add(name, arms.ToDictionary(pair => pair.Key, pair =>
            {
                var rows = cases.Where(c => pair.Value.ContainsKey(c.Id)).Select(c => pair.Value[c.Id]).ToArray();
                var measured = rows.Count(r => r.Outcome != IdentityOutcome.Unmeasured);
                var correct = rows.Count(r => r.Outcome == IdentityOutcome.Correct);
                var wrong = rows.Count(r => r.Outcome == IdentityOutcome.Wrong);
                return new IdentityCalibrationScore(cases.Count, measured, cases.Select(c => c.WorldId).Distinct().Count(),
                    correct, wrong, rows.Count(r => r.Outcome == IdentityOutcome.Abstained),
                    measured == 0 ? null : (double)correct / measured,
                    new(rows.Count(r => r.Context == IdentityObservation.Present), rows.Count(r => r.Context == IdentityObservation.Absent),
                        rows.Count(r => r.Context == IdentityObservation.Unknown)),
                    measured == 0 || wrongWeight is null ? null : (double)(correct - wrongWeight.Value * wrong) / measured);
            }));
        }

        double? Accuracy(string cohort, IdentityArm arm) => cohorts[cohort].GetValueOrDefault(arm)?.Accuracy;

        void AddGate(string id, double threshold, double? observed) =>
            gates.Add(new(id, !compatible || observed is null ? null : observed.Value + 1e-12 >= threshold, threshold, observed));

        double? Delta(string id, IdentityCaseDescriptor[] cases, IdentityArm baseline)
        {
            if (!compatible)
                return null;
            var oracle = arms[IdentityArm.Oracle];
            var other = arms[baseline];
            var delta = CompareByWorld(cases.Select(c =>
                (c.WorldId, oracle[c.Id].Outcome == IdentityOutcome.Correct, other[c.Id].Outcome == IdentityOutcome.Correct)));
            deltas.Add(id, delta);
            return delta.Delta;
        }
    }

    internal static IdentityPairedDelta CompareByWorld(IEnumerable<(string World, bool OracleCorrect, bool OtherCorrect)> pairs)
    {
        var worlds = pairs.GroupBy(p => p.World, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (Count: g.Count(), Difference: g.Sum(p => (p.OracleCorrect ? 1 : 0) - (p.OtherCorrect ? 1 : 0))))
            .ToArray();
        var total = worlds.Sum(w => w.Count);
        if (total == 0)
            throw new ArgumentException("Paired uncertainty requires at least one world.", nameof(pairs));

        var replicates = new double[2000];
        var random = new Random(24131); // DevSkim: ignore DS148264 — a fixed seed makes the statistical bootstrap reproducible.
        for (var iteration = 0; iteration < replicates.Length; iteration++)
        {
            var count = 0;
            var difference = 0;
            for (var draw = 0; draw < worlds.Length; draw++)
            {
                var sampled = worlds[random.Next(worlds.Length)];
                count += sampled.Count;
                difference += sampled.Difference;
            }
            replicates[iteration] = (double)difference / count;
        }
        Array.Sort(replicates);
        return new(total, worlds.Length, (double)worlds.Sum(w => w.Difference) / total, replicates[49], replicates[1949]);
    }
}

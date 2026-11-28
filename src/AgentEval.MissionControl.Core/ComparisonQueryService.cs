// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Indexing;
using AgentEval.Comparison;
using AgentEval.Output;
using AgentEval.Results.Adapters.Comparison;
using AgentEval.Results.Suites;
using System.Text.Json.Serialization;

namespace AgentEval.MissionControl.Core;

/// <summary>Exact selected index revision and sealed pair; suitable for saving without a latest-run fallback.</summary>
public sealed record ComparisonPairBinding(string IndexInstanceId, long IndexGeneration, string BaselineRunHash, string CandidateRunHash);
/// <summary>Two explicit source IDs and policy. Expected binds a refresh/reopened pair to its prior revision and hashes.</summary>
public sealed record ComparisonQueryRequest(string BaselineSourceId, string CandidateSourceId, bool Strict = false, ComparisonPairBinding? Expected = null)
{
    /// <summary>Includes operational observations for the trade-off view. The default preserves the existing report shape.</summary>
    public bool IncludeTradeOff { get; init; }
    /// <summary>Explicitly requests case-level differences for the eligible subset of an incomparable pair.</summary>
    public bool IncludeComparableSubset { get; init; }
}
/// <summary>Host-owned pair limits; each may tighten but cannot exceed the documented ceilings.</summary>
public sealed class ComparisonQueryLimits
{
    /// <summary>Aggregate captured source bytes, 1..64 MiB.</summary>
    public long MaxCaptureBytes { get; init; } = 64L << 20;
    /// <summary>Selected observations across both runs, 1..2000.</summary>
    public int MaxObservations { get; init; } = 2000;
    /// <summary>Directly linked trial observations across both runs, 1..20000; checked before statistical work.</summary>
    public int MaxTrialObservations { get; init; } = 20_000;
    /// <summary>Serialized detached report bytes, 1..2 MiB.</summary>
    public int MaxResponseBytes { get; init; } = 2 << 20;
    internal void Validate()
    {
        if (MaxCaptureBytes is < 1 or > (64L << 20) || MaxObservations is < 1 or > 2000 || MaxTrialObservations is < 1 or > 20_000 || MaxResponseBytes is < 1 or > (2 << 20))
            throw new ArgumentOutOfRangeException(nameof(ComparisonQueryLimits), "Expected: comparison limits within shared ceilings. Actual: invalid limits. " +
                "Suggestions: use documented finite limits. Because: the host cannot remove query budgets.");
    }
}
/// <summary>Content-free selected identity and custody; no physical location or full definition body is returned.</summary>
public sealed record ComparisonRunEvidence(string SourceId, string RunId, string RunHash, string? SubjectRef, string? SubjectKind,
    string? SubjectVersion, string? SuiteRef, string? SuiteVersion, string SuiteScope, string? SuiteContentDigest,
    string? DefinitionDigest, bool? Frozen, string Status, string Integrity, bool Imported, IReadOnlyList<string> Asserted, string? AbortReason)
{
    /// <summary>Integrity was verified; this query does not apply a signature trust policy.</summary>
    public string SignatureTrust => "not_checked";
}
/// <summary>Full-definition compatibility is shown separately from the score engine's eligibility policy.</summary>
public sealed record ComparisonSuiteCompatibility(string Policy, bool Compatible, string Reason, string Description);
/// <summary>One recorded scalar observation; null values/metrics/trials retain their absence.</summary>
public sealed record ComparisonCaseObservation(string Name, double? Value, bool Passed, AefComparisonMetric? Metric,
    AefComparisonObservation? Provenance, ComparabilityFacts? Instrument, string? StimulusHash)
{
    /// <summary>Recorded census, conditional estimates and separately retained producer interval; raw trials are not returned.</summary>
    public ComparisonObservationUncertainty? Uncertainty { get; init; }
}
/// <summary>One union case and its axes. Delta is absent for every case when the whole pair is incomparable.</summary>
public sealed record VerifiedComparisonCase(string ScenarioId, string Change, ComparisonCaseObservation? Baseline,
    ComparisonCaseObservation? Candidate, double? Delta, IReadOnlyList<ComparabilityAxis> Axes)
{
    /// <summary>Conditional candidate-minus-baseline bounds, or typed reasons; whole-pair refusal withholds both differences.</summary>
    public ComparisonCaseUncertainty? Uncertainty { get; init; }
}
/// <summary>Descriptive operational observations matched to one report case. A null arm has no selected result for these measurements.</summary>
public sealed record ComparisonTradeOffCase(string ScenarioId, AefComparisonOperations? Baseline, AefComparisonOperations? Candidate);

/// <summary>A detached sealed-execution comparison; a report can be available while its comparison verdict refuses deltas.</summary>
public sealed record VerifiedComparisonReport(ComparisonPairBinding Binding, ComparisonRunEvidence Baseline, ComparisonRunEvidence Candidate,
    ComparisonSuiteCompatibility SuiteCompatibility, bool Strict, ComparisonVerdict Verdict, IReadOnlyList<string> RefusalReasons,
    int Matched, int? Recovered, int? Regressed, int ScenariosWithoutAFloor, int JudgeGradedItsOwnSubject,
    IReadOnlyList<string> NotMeasuredScenarios, IReadOnlyList<string> BaselineOnly, IReadOnlyList<string> CandidateOnly,
    IReadOnlyList<VerifiedComparisonCase> Cases)
{
    /// <summary>Requested operational observations. Omitted in the existing score-only report.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ComparisonTradeOffCase>? TradeOff { get; init; }

    /// <summary>Opt-in case-level projection. The whole-pair verdict, totals and case differences retain their original meaning.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ComparisonSubset? ComparableSubset { get; init; }

    /// <summary>Comparison uses sealed execution values; overlay-effective decisions and view time belong to evidence detail.</summary>
    public string Basis => "sealed-execution";
    /// <summary>Conditional exact sign tests over matched selected case rollups, never over raw repeated trial ordinals.</summary>
    public IReadOnlyList<ComparisonMatchedCaseInference> MatchedCaseInference { get; init; } = [];
    /// <summary>Whole-pair refusal withholds every case-family test.</summary>
    public string MatchedCaseInferenceState => Verdict != ComparisonVerdict.Comparable ? "withheld-incomparable"
        : MatchedCaseInference.Any(g => g.PValue is not null) ? "conditional-case-tests-available" : "not-established";
    /// <summary>Availability of conditional score-difference intervals; this is not a statistical verdict or sampling-design certification.</summary>
    public string Uncertainty => Verdict != ComparisonVerdict.Comparable ? "withheld-incomparable"
        : Cases.Count > 0 && Cases.All(c => c.Uncertainty?.ScoreDifference.Interval is not null) ? "conditional-intervals-available"
        : Cases.Any(c => c.Uncertainty?.ScoreDifference.Interval is not null) ? "partial-conditional-intervals" : "not-established";
    /// <summary>Assumptions and scope travel with the detached report; no cross-run trial pairing or family-wide claim is inferred.</summary>
    public IReadOnlyList<string> UncertaintyAssumptions => [
        "Mean bounds require independent bounded trial scores within each arm; passed-state bounds require independent Bernoulli trials with a common probability within each arm.",
        "Trial intervals condition on sample sizes fixed independently of observed outcomes, without outcome-dependent stopping.",
        "Sampling assumptions are conditional and are not established by the run artifact.",
        "Difference bounds use two 97.5% marginal intervals for at least 95% joint coverage; no independence between arms or ordinal trial pairing is assumed.",
        "Bounds are casewise, without correction across cases; an interval containing zero does not prove equivalence.",
        "Matched-case sign tests assume independent case pairs with equiprobable positive/negative signs under the null, conditional on non-tied pairs after producer rollup; trial repetitions never increase case n.",
        "Matched-case tests are grouped by exact metric meaning. Adjusted p values use Bonferroni across all metric groups in this report; no preregistration or automatic gate verdict is claimed.",
        "The reported adjustments do not correct exploratory selection across other runs, repeated comparisons or dashboards."];
}
/// <summary>Bounded comparison of two configured source IDs using verified source bytes and the existing shared engine.</summary>
public interface IComparisonQueryService
{
    /// <summary>Never compares cached index scores; rejects stale revisions, selected hash mismatches and invalid evidence without partial data.</summary>
    QueryResult<VerifiedComparisonReport> Compare(ComparisonQueryRequest request, CancellationToken cancellationToken = default);
}
/// <summary>Composes configured root access, bounded AEF readers and existing comparison/compatibility services.</summary>
public sealed partial class ComparisonQueryService : IComparisonQueryService
{
    private readonly ConfiguredAefSelection? _selection;
    private readonly IBoundedAefComparisonReader? _reader;
    private readonly ISuiteCompatibilityEvaluator? _compatibility;
    private readonly ComparisonQueryLimits _limits;
    private readonly IComparisonUncertaintyCalculator _uncertainty = new ComparisonUncertaintyCalculator();
    /// <summary>Creates an explicitly unconfigured capability without storage discovery or writes.</summary>
    public ComparisonQueryService() => _limits = new();
    /// <summary>Configuration grants root access; indexed bindings alone never authorize a path.</summary>
    public ComparisonQueryService(IEvidenceSourceLookup lookup, IBoundedAefComparisonReader reader,
        ISuiteCompatibilityEvaluator compatibility, IEnumerable<EvidenceIndexRoot> roots, ComparisonQueryLimits? limits = null,
        IComparisonUncertaintyCalculator? uncertainty = null)
    {
        _limits = limits ?? new(); _limits.Validate();
        _selection = new(lookup, roots);
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _compatibility = compatibility ?? throw new ArgumentNullException(nameof(compatibility));
        _uncertainty = uncertainty ?? new ComparisonUncertaintyCalculator();
    }
    /// <inheritdoc />
    public QueryResult<VerifiedComparisonReport> Compare(ComparisonQueryRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_selection is null) return new(QueryState.NotConfigured, null, "not-configured");
        if (request is null || !Hash(request.BaselineSourceId) || !Hash(request.CandidateSourceId) ||
            request.Expected is { } expected && (string.IsNullOrWhiteSpace(expected.IndexInstanceId) || expected.IndexInstanceId.Length > 256
                || expected.IndexGeneration < 0 || !Hash(expected.BaselineRunHash) || !Hash(expected.CandidateRunHash)))
            return new(QueryState.InvalidRequest, null, "invalid-comparison-selection");
        try
        {
            var left = _selection.Resolve(request.BaselineSourceId, cancellationToken);
            if (left.Data is null) return new(left.State, null, left.Code);
            var right = _selection.Resolve(request.CandidateSourceId, cancellationToken);
            if (right.Data is null) return new(right.State, null, right.Code);
            var baseline = left.Data; var candidate = right.Data;
            var binding = new ComparisonPairBinding(baseline.Selection.InstanceId, baseline.Selection.Generation, baseline.RunHash, candidate.RunHash);
            if (!SameRevision(baseline, candidate) || request.Expected is not null && request.Expected != binding)
                return new(QueryState.StaleCursor, null, "selection-changed");
            var a = _reader!.Read(baseline.Directory, baseline.RunHash, _limits.MaxCaptureBytes, cancellationToken);
            var remaining = _limits.MaxCaptureBytes - a.CapturedBytes;
            if (a.CapturedBytes < 0 || remaining < 1) return new(QueryState.ResourceLimit, null, "comparison-capture-limit");
            var b = _reader.Read(candidate.Directory, candidate.RunHash, remaining, cancellationToken);
            if (b.CapturedBytes < 0 || b.CapturedBytes > remaining) return new(QueryState.ResourceLimit, null, "comparison-capture-limit");
            if (a.Identity.RunHash != baseline.RunHash || a.Run.RunHash != baseline.RunHash || a.Run.Integrity != "intact" ||
                b.Identity.RunHash != candidate.RunHash || b.Run.RunHash != candidate.RunHash || b.Run.Integrity != "intact")
                return new(QueryState.Unavailable, null, "comparison-identity-mismatch");
            if (a.Run.Scenarios.Count > _limits.MaxObservations - b.Run.Scenarios.Count)
                return new(QueryState.ResourceLimit, null, "comparison-observation-limit");
            if (a.Run.TrialPopulations.Values.Sum(p => (long)p.Trials.Count) + b.Run.TrialPopulations.Values.Sum(p => (long)p.Trials.Count) > _limits.MaxTrialObservations)
                return new(QueryState.ResourceLimit, null, "comparison-trial-observation-limit");
            cancellationToken.ThrowIfCancellationRequested();
            var compared = a.Run.CompareTo(b.Run, request.Strict);
            var suite = _compatibility!.Compare(a.Identity, b.Identity);
            var eligible = compared.Verdict == ComparisonVerdict.Comparable;
            var matches = compared.Scenarios.ToDictionary(s => s.ScenarioId, StringComparer.Ordinal);
            var aCases = a.Run.Scenarios.ToDictionary(s => s.Id, StringComparer.Ordinal);
            var bCases = b.Run.Scenarios.ToDictionary(s => s.Id, StringComparer.Ordinal);
            var aUncertainty = PrepareUncertainty(a.Run, cancellationToken);
            var bUncertainty = PrepareUncertainty(b.Run, cancellationToken);
            var cases = aCases.Keys.Concat(bCases.Keys).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).Select(id =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var before = Observation(a.Run, aCases.GetValueOrDefault(id), aUncertainty.GetValueOrDefault(id));
                var after = Observation(b.Run, bCases.GetValueOrDefault(id), bUncertainty.GetValueOrDefault(id));
                matches.TryGetValue(id, out var match);
                var delta = eligible ? match?.ScoreDelta : null;
                var change = before is null ? "added" : after is null ? "removed" : !eligible ? "not-comparable"
                    : match?.BothMeasured != true ? "not-measured" : !before.Passed && after.Passed ? "recovered"
                    : before.Passed && !after.Passed ? "regressed" : delta == 0 ? "unchanged"
                    : before.Metric?.Direction == "higher_better" ? delta > 0 ? "improved" : "regressed"
                    : before.Metric?.Direction == "lower_better" ? delta < 0 ? "improved" : "regressed" : "changed";
                return new VerifiedComparisonCase(id, change, before, after, delta, match?.Axes ?? [])
                {
                    Uncertainty = Difference(aUncertainty.GetValueOrDefault(id), bUncertainty.GetValueOrDefault(id),
                        before?.Metric, eligible, match?.BothMeasured == true),
                };
            }).ToArray();
            var report = new VerifiedComparisonReport(binding, Identity(request.BaselineSourceId, a), Identity(request.CandidateSourceId, b),
                new(SuiteCompatibility.Policy, suite.Compatible, suite.Reason, suite.Description), request.Strict, compared.Verdict,
                compared.RefusalReasons, compared.Scenarios.Count, eligible ? compared.Recovered : null, eligible ? compared.Regressed : null,
                compared.ScenariosWithoutAFloor.Count, compared.ScenariosWhereTheJudgeGradedItsOwnSubject.Count,
                compared.NotMeasuredScenarios, compared.BaselineOnly, compared.CandidateOnly, cases)
            {
                MatchedCaseInference = CaseInference(cases, eligible, cancellationToken),
                TradeOff = request.IncludeTradeOff ? cases.Select(item => new ComparisonTradeOffCase(item.ScenarioId,
                    a.Run.Operations.GetValueOrDefault(item.ScenarioId), b.Run.Operations.GetValueOrDefault(item.ScenarioId))).ToArray() : null,
                ComparableSubset = request.IncludeComparableSubset
                    ? ProjectSubset(compared, cases, matches, aUncertainty, bUncertainty, cancellationToken) : null,
            };
            if (!QueryJsonBudget.Fits(report, _limits.MaxResponseBytes)) return new(QueryState.ResourceLimit, null, "comparison-response-limit");
            // Do not publish an old successful pair if either index selection changed during the reads.
            var finalLeft = _selection.Resolve(request.BaselineSourceId, cancellationToken);
            var finalRight = _selection.Resolve(request.CandidateSourceId, cancellationToken);
            if (finalLeft.Data is null || finalRight.Data is null || !SameSelection(baseline, finalLeft.Data) || !SameSelection(candidate, finalRight.Data))
                return new(QueryState.StaleCursor, null, "selection-changed");
            cancellationToken.ThrowIfCancellationRequested();
            return new(QueryState.Available, report, null);
        }
        catch (EvidenceIndexException error)
        {
            return error.Code switch
            {
                "invalid-page-request" => new(QueryState.InvalidRequest, null, "invalid-comparison-selection"),
                "size-limit" or "snapshot-limit" or "page-byte-limit" => new(QueryState.ResourceLimit, null, "comparison-capture-limit"),
                _ => new(QueryState.Unavailable, null, "evidence-unavailable")
            };
        }
        catch (AefComparisonCaptureException error) { return new(error.Code == "capture-limit" ? QueryState.ResourceLimit : QueryState.Unavailable, null, error.Code == "capture-limit" ? "comparison-capture-limit" : "evidence-unavailable"); }
        catch (InvalidDataException) { return new(QueryState.Unavailable, null, "comparison-observations-unavailable"); }
        catch (FormatException) { return new(QueryState.Unavailable, null, "invalid-comparison-evidence"); }
        catch (IOException) { return new(QueryState.Unavailable, null, "evidence-unavailable"); }
        catch (UnauthorizedAccessException) { return new(QueryState.Unavailable, null, "evidence-unavailable"); }
    }
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
    private static bool SameRevision(ResolvedAefSelection a, ResolvedAefSelection b) => a.Selection.InstanceId == b.Selection.InstanceId && a.Selection.Generation == b.Selection.Generation;
    private static bool SameSelection(ResolvedAefSelection a, ResolvedAefSelection b) => SameRevision(a, b) && a.RunHash == b.RunHash && a.Selection.Source == b.Selection.Source;
    private static ComparisonCaseObservation? Observation(AefComparisonRun run, ScenarioResult? scenario, PreparedUncertainty? uncertainty) => scenario is null ? null : new(scenario.Name,
        scenario.Score, scenario.Passed, run.Metrics.GetValueOrDefault(scenario.Id), run.Observations.GetValueOrDefault(scenario.Id), scenario.Comparability, scenario.StimulusHash)
        { Uncertainty = uncertainty?.Summary };
    private static ComparisonRunEvidence Identity(string source, CapturedAefComparison captured)
    {
        var id = captured.Identity; var run = captured.Run;
        return new(source, id.RunId, id.RunHash, id.SubjectRef, id.SubjectKind, id.SubjectVersion, id.SuiteRef, id.SuiteVersion, id.Scope,
            id.ContentDigest, id.Definition?.Digest, id.Definition?.Frozen, run.Status, run.Integrity, run.Imported, run.Asserted, run.AbortReason);
    }
}

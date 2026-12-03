// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Indexing;
using AgentEval.Models;
using AgentEval.Output;
using AgentEval.Results.Adapters.Comparison;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Suites;
using AgentEval.Results.Integrity;
using AgentEval.Results.Writing;

namespace AgentEval.MissionControl.Core.Tests;

// Synthetic unit evidence, produced through the real native writer and SQLite index. No provider invocation.
public sealed partial class ComparisonQueryServiceTests : IDisposable
{
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "mc-pair-query-" + Guid.NewGuid().ToString("N"));
    private EvidenceIndexRoot Root => new("unit", Path.Combine(_temporary, "evidence"), IndexedEvidenceKind.Aef);
    private EvidenceIndexOptions Options => new() { DatabasePath = Path.Combine(_temporary, "index.sqlite") };
    private readonly SqliteEvidenceIndexWriter _index;
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    public ComparisonQueryServiceTests()
    {
        Directory.CreateDirectory(Root.Directory);
        _index = new(Options, new SqliteEvidenceIndexSchema()); _index.BindRoots([Root]);
    }
    private static string Digest(char value) => "sha256:" + new string(value, 64);
    [Fact]
    public void Compare_IntactGenericAefWithoutASelectedComparisonMetric_ReturnsTypedAbsence()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "completed-eval");
        var directory = Path.Combine(Root.Directory, "generic-aef");
        foreach (var file in Directory.GetFiles(fixture, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(directory, Path.GetRelativePath(fixture, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!); File.Copy(file, destination);
        }
        var source = new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId, "generic-aef", directory);
        Assert.Equal(IndexedVerification.Intact, source.Verification);
        var id = _index.Upsert(source).SourceId;
        var candidate = Write("native-candidate");
        var result = Service().Compare(new(id, candidate.Id));
        Assert.Equal(QueryState.Unavailable, result.State);
        Assert.Equal("comparison-observations-unavailable", result.Code); Assert.Null(result.Data);
    }
    private (string Id, string Directory) Write(string name, bool passed = false, string[]? ids = null,
        char policy = 'a', char stimulus = 'b', int trials = 1, bool missing = false, string? changedPolicyCase = null,
        int? missingTrial = null, int? plannedTrials = null,AefCommandGate? gate=null,int? failTrial=null,
        Func<int, PerformanceMetrics?>? performance = null, string? missingCase = null)
    {
        ids ??= ["case"];
        var definition = new SuiteDefinitionReader().Read(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["schemaVersion"] = "1.0", ["kind"] = "dataset", ["suiteRef"] = "dataset:unit", ["definitionVersion"] = "1", ["frozen"] = true,
            ["inputs"] = new JsonObject { ["dataset"] = SuiteDefinitionManifest.Hash("[]"u8) }, ["definition"] = new JsonObject { ["private-rubric"] = "secret definition body" },
            ["caseIds"] = new JsonArray(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
        }.ToJsonString()));
        using var run = AefEvalWriter.Start(Path.Combine(Root.Directory, name), new()
        {
            SubjectRef = "agent:unit", SubjectVersion = "prompt:" + name, TargetMode = AefTargetMode.Mocked,
            DatasetName = "unit", DatasetBytes = "[]"u8.ToArray(), Definition = definition, ContentCapture = AefContentCapture.On,
            Comparisons = ids.ToDictionary(id => id, id => new AefEvalComparisonPolicy(Digest(id == changedPolicyCase ? 'e' : policy), Digest(stimulus), EvaluationInstrumentKind.Deterministic)),
        }, Start, (plannedTrials ?? trials) == 1 ? null : plannedTrials ?? trials, (plannedTrials ?? trials) == 1 ? null : 1);
        foreach (var id in ids)
            for (var i = 0; i < trials; i++)
                run.Add(new TestResult { TestName = "unit", Passed = passed && i != failTrial, Score = passed && i != failTrial ? 100 : 0,
                    Performance = performance?.Invoke(i) }, id, 80, null, null,
                    missing || i == missingTrial || id == missingCase ? new AefCaseAbsence(AefState.NotMeasured, "unit input unavailable") : null,
                    !missing && i != missingTrial && id != missingCase);
        var directory = run.Complete(Start.AddSeconds(1),gate:gate,abortReason: plannedTrials > trials ? "unit interrupted" : null).Directory;
        var relative = Path.GetRelativePath(Root.Directory, directory).Replace('\\', '/');
        return (_index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId, relative, directory)).SourceId, directory);
    }
    private static IBoundedAefComparisonReader Reader() => new BoundedAefComparisonReader(new AefComparisonReader(), new SuiteIdentityReader());
    private ComparisonQueryService Service(ComparisonQueryLimits? limits = null, IBoundedAefComparisonReader? reader = null,
        EvidenceIndexRoot[]? roots = null) => new(new SqliteEvidenceSourceLookup(Options), reader ?? Reader(), new SuiteCompatibilityEvaluator(), roots ?? [Root], limits);

    [Fact]
    public void Compare_UnconfiguredInvalidAndCancelledSelections_PreserveTypedAbsence()
    {
        var unconfigured = new ComparisonQueryService();
        Assert.Equal(QueryState.NotConfigured, unconfigured.Compare(new("a", "b")).State);
        Assert.Throws<OperationCanceledException>(() => unconfigured.Compare(new("a", "b"), new(true)));
        var invalid = Service().Compare(new("not-an-id", new string('b', 64)));
        Assert.Equal(QueryState.InvalidRequest, invalid.State); Assert.Null(invalid.Data);
        Assert.Equal(QueryState.NotFound, Service().Compare(new(new string('a', 64), new string('b', 64))).State);
        Assert.Throws<ArgumentOutOfRangeException>(() => Service(new() { MaxCaptureBytes = (64L << 20) + 1 }));
    }
    [Fact]
    public void Compare_ActualNativePair_UsesTheSharedEngineAndDetachedIdentityWithoutDefinitionContent()
    {
        var left = Write("baseline"); var right = Write("candidate", true);
        var result = Service().Compare(new(left.Id, right.Id));
        Assert.Equal(QueryState.Available, result.State); var report = result.Data!;
        Assert.Equal(ComparisonVerdict.Comparable, report.Verdict); Assert.Equal(1, report.Recovered); Assert.Equal(0, report.Regressed);
        var expected = new AefComparisonReader().Read(left.Directory).CompareTo(new AefComparisonReader().Read(right.Directory));
        Assert.Equal(Assert.Single(expected.Scenarios).ScoreDelta, Assert.Single(report.Cases).Delta);
        Assert.Equal("recovered", Assert.Single(report.Cases).Change);
        Assert.NotNull(Assert.Single(report.Cases).Baseline!.Provenance!.ResultId);
        Assert.Null(Assert.Single(report.Cases).Baseline!.Provenance!.Trials);
        Assert.True(report.SuiteCompatibility.Compatible); Assert.Equal("not_checked", report.Baseline.SignatureTrust);
        Assert.Equal("sealed-execution", report.Basis); Assert.Equal("not-established", report.Uncertainty);
        var json = QueryReportJson.Encode(report).ToJsonString();
        Assert.DoesNotContain("secret definition body", json); Assert.DoesNotContain(_temporary, json);
        Assert.Equal(report.Binding, Service().Compare(new(left.Id, right.Id, Expected: report.Binding)).Data!.Binding);
    }
    [Fact]
    public void Compare_StrictAndPolicyMismatch_RefuseEveryDeltaWithoutPartialSuccess()
    {
        var left = Write("baseline"); var right = Write("candidate", true, policy: 'd');
        var changed = Service().Compare(new(left.Id, right.Id)).Data!;
        Assert.Equal(ComparisonVerdict.Incomparable, changed.Verdict); Assert.Null(changed.Recovered);
        Assert.All(changed.Cases, item => Assert.Null(item.Delta));
        Assert.Contains(changed.Cases.Single().Axes, axis => axis.Name == "evaluationPolicyDigest" && axis.State == ComparabilityAxisState.Mismatch);
        var strict = Service().Compare(new(left.Id, left.Id, Strict: true)).Data!;
        Assert.Equal(ComparisonVerdict.Incomparable, strict.Verdict); Assert.Null(strict.Cases.Single().Delta);
        Assert.Contains(strict.Cases.Single().Axes, axis => axis.State == ComparabilityAxisState.Unpinned);
    }
    [Fact]
    public void Compare_NewRemovedAndNoCommonCases_NeverPublishPartialSubsetDeltas()
    {
        var left = Write("baseline", ids: ["same", "old"]); var right = Write("candidate", true, ["same", "new"]);
        var report = Service().Compare(new(left.Id, right.Id)).Data!;
        Assert.Equal(ComparisonVerdict.Incomparable, report.Verdict);
        Assert.Equal(new[] { "old" }, report.BaselineOnly); Assert.Equal(new[] { "new" }, report.CandidateOnly);
        Assert.Contains(report.Cases, item => item.Change == "added"); Assert.Contains(report.Cases, item => item.Change == "removed");
        Assert.All(report.Cases, item => Assert.Null(item.Delta));
        var other = Write("unrelated", ids: ["other"]);
        Assert.Equal(0, Service().Compare(new(left.Id, other.Id)).Data!.Matched);
    }
    [Fact]
    public void Compare_OneMatchingCaseAndOneBlockedCase_WithholdsTheMatchingCasesDeltaToo()
    {
        var left = Write("baseline", ids: ["stable", "changed"]);
        var right = Write("candidate", true, ["stable", "changed"], changedPolicyCase: "changed");
        var report = Service().Compare(new(left.Id, right.Id)).Data!;
        Assert.Equal(ComparisonVerdict.Incomparable, report.Verdict);
        Assert.DoesNotContain(report.Cases.Single(item => item.ScenarioId == "stable").Axes, axis => axis.State == ComparabilityAxisState.Mismatch);
        Assert.All(report.Cases, item => Assert.Null(item.Delta));
    }
    [Fact]
    public void Compare_RecordedTrialsAndNotMeasuredValues_RetainsConditionalBoundsAndHonestMissingCounts()
    {
        var left = Write("trials-left", trials: 3); var right = Write("trials-right", true, trials: 3);
        var report = Service().Compare(new(left.Id, right.Id)).Data!;
        Assert.Equal(3, report.Cases.Single().Baseline!.Provenance!.Trials);
        Assert.Equal(3, report.Cases.Single().Candidate!.Provenance!.PassedTrials);
        Assert.Equal("conditional-intervals-available", report.Uncertainty);
        var uncertainty = report.Cases.Single().Uncertainty!;
        Assert.Equal(3, uncertainty.ScoreDifference.BaselineN); Assert.Equal(3, uncertainty.ScoreDifference.CandidateN);
        Assert.True(uncertainty.ScoreDifference.Interval!.Lower < 0); // n=3 does not resolve the extreme observed delta.
        Assert.True(uncertainty.ScoreDifference.Interval.Upper > 0);
        var missing = Write("missing", missing: true);
        var absent = Service().Compare(new(missing.Id, right.Id)).Data!;
        Assert.Null(absent.Cases.Single().Baseline!.Value); Assert.Null(absent.Cases.Single().Delta);
        Assert.Contains("case", absent.NotMeasuredScenarios);
        Assert.Equal("repeat-count-not-recorded", absent.Cases.Single().Baseline!.Uncertainty!.ScoreMean.NotEstablishedReason);
    }
    [Fact]
    public void Compare_TamperedSelectedRunAndUnconfiguredRoot_RefuseWithoutPartialData()
    {
        var left = Write("baseline"); var right = Write("candidate", true);
        var before = Service().Compare(new(left.Id, right.Id)).Data!;
        File.AppendAllText(Path.Combine(left.Directory, "results.ndjson"), " ");
        var after = Service().Compare(new(left.Id, right.Id, Expected: before.Binding));
        Assert.Equal(QueryState.Unavailable, after.State); Assert.Null(after.Data);
        Assert.Equal(QueryState.NotFound, Service(roots: []).Compare(new(left.Id, right.Id)).State);
        var other = Path.Combine(_temporary, "other-root"); Directory.CreateDirectory(other);
        Assert.Equal("root-binding-mismatch", Service(roots: [Root with { Directory = other }]).Compare(new(left.Id, right.Id)).Code);
    }
    [Fact]
    public void Compare_ChangedSavedHashOrIndexRevision_RefusesInsteadOfSelectingLatest()
    {
        var left = Write("baseline"); var right = Write("candidate", true);
        var binding = Service().Compare(new(left.Id, right.Id)).Data!.Binding;
        var hashChanged = Service().Compare(new(left.Id, right.Id, Expected: binding with { CandidateRunHash = new string('e', 64) }));
        Assert.Equal(QueryState.StaleCursor, hashChanged.State); Assert.Null(hashChanged.Data);
        _ = Write("new-source");
        Assert.Equal(QueryState.StaleCursor, Service().Compare(new(left.Id, right.Id, Expected: binding)).State);
    }
    [Theory]
    [InlineData("capture", "comparison-capture-limit")]
    [InlineData("observations", "comparison-observation-limit")]
    [InlineData("response", "comparison-response-limit")]
    public void Compare_ResourceBudget_RefusesTheWholeReport(string kind, string code)
    {
        var left = Write("baseline"); var right = Write("candidate", true);
        var limits = kind == "capture" ? new ComparisonQueryLimits { MaxCaptureBytes = 100 }
            : kind == "observations" ? new ComparisonQueryLimits { MaxObservations = 1 } : new ComparisonQueryLimits { MaxResponseBytes = 100 };
        var result = Service(limits).Compare(new(left.Id, right.Id));
        Assert.Equal(QueryState.ResourceLimit, result.State); Assert.Equal(code, result.Code); Assert.Null(result.Data);
    }
    [Fact]
    public void Compare_ResponseBudget_CountsTheActualRenderedEnumAndPropertyNames()
    {
        var left = Write("baseline"); var right = Write("candidate", true);
        var report = Service().Compare(new(left.Id, right.Id)).Data!;
        var bytes = Encoding.UTF8.GetByteCount(QueryReportJson.Encode(report).ToJsonString());
        Assert.Equal(QueryState.Available, Service(new() { MaxResponseBytes = bytes }).Compare(new(left.Id, right.Id)).State);
        var limited = Service(new() { MaxResponseBytes = bytes - 1 }).Compare(new(left.Id, right.Id));
        Assert.Equal(QueryState.ResourceLimit, limited.State); Assert.Null(limited.Data);
    }
    [Fact]
    public void Compare_IndexChangesDuringEvidenceRead_DiscardsTheEarlierSuccessfulPair()
    {
        var left = Write("baseline"); var right = Write("candidate", true);
        var reader = new CallbackReader(Reader(), () => Write("concurrent"));
        var result = Service(reader: reader).Compare(new(left.Id, right.Id));
        Assert.Equal(QueryState.StaleCursor, result.State); Assert.Null(result.Data);
    }
    private sealed class CallbackReader(IBoundedAefComparisonReader inner, Action callback) : IBoundedAefComparisonReader
    {
        private bool _called;
        public CapturedAefComparison Read(string directory, string runHash, long maximumBytes, CancellationToken cancellationToken = default)
        {
            var result = inner.Read(directory, runHash, maximumBytes, cancellationToken);
            if (!_called) { _called = true; callback(); }
            return result;
        }
    }
    public void Dispose() { _index.Dispose(); if (Directory.Exists(_temporary)) Directory.Delete(_temporary, true); }
}

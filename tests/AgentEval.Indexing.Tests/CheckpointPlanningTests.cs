// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Results;
using AgentEval.Results.Checkpoints;
using AgentEval.Results.Integrity;
using AgentEval.Results.Schemas;
using AgentEval.Results.Writing;

namespace AgentEval.Indexing.Tests;

public sealed class CheckpointPlanningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ae-planning-" + Guid.NewGuid().ToString("N"));
    private static readonly AefTime At = AefTime.Parse("2026-11-26T12:00:00Z");
    private static CheckpointPlanningSubject Subject => new() { Ref = "agent:generated-planning", Version = "1" };
    private static CheckpointTemplate Template(string kind = "evidence-present", string? freshness = null)
    {
        var lane = new JsonObject { ["lane"] = "quality", ["blocking"] = true, ["runs"] = new JsonArray(),
            ["rule"] = kind == "severity" ? new JsonObject { ["kind"] = kind, ["max"] = "none" } :
                new JsonObject { ["kind"] = kind, ["runs"] = 1 } };
        if (freshness is not null) lane["freshness"] = freshness;
        return new CheckpointTemplateReader().Read(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["schemaVersion"] = "1.0", ["ref"] = "template:generated-planning", ["version"] = "1",
            ["description"] = "GENERATED local protocol test configuration, not provider evidence", ["lanes"] = new JsonArray(lane),
            ["ruleSources"] = new JsonObject { ["quality"] = new JsonObject { ["ref"] = "policy:generated", ["version"] = "1" } },
            ["suites"] = new JsonArray(new JsonObject { ["ref"] = "suite:generated", ["version"] = "1", ["lane"] = "quality" }),
            ["execution"] = new JsonObject { ["contentCapture"] = "off", ["targetMode"] = "live", ["isolation"] = "process", ["provider"] = "local" },
            ["limits"] = new JsonObject { ["maxUsd"] = 1, ["cases"] = 2, ["timeout"] = "PT90S" }
        }.ToJsonString()));
    }
    private PlanningRunSelection Run(string name = "one", string subject = "agent:generated-planning", string version = "1",
        string suite = "suite:generated", string suiteVersion = "1", bool failed = false, bool mocked = false, bool aborted = false,
        int age = 0)
    {
        var directory = Path.Combine(_root, "evidence", name);
        var ended = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero).AddSeconds(-age);
        var writer = AefRunWriter.Create(directory, new AefRunHeader
        {
            RunId = name, Producer = new() { Name = "generated-planning-protocol-test", Version = "1" },
            Subject = new() { Ref = subject, Kind = AefSubjectKind.Agent, Version = version },
            Suite = new() { Ref = suite, Version = suiteVersion, Frozen = false },
            StartedAt = ended.AddSeconds(-1), ContentCapture = AefContentCapture.Off,
            Execution = new() { TargetMode = mocked ? AefTargetMode.Mocked : AefTargetMode.Live }
        });
        writer.AddResult(new() { CaseId = "case-1", Path = "quality", Evaluator = new("code:quality"),
            State = failed ? AefState.Failed : AefState.Passed, Severity = failed ? AefSeverity.High : null });
        writer.Close(aborted ? AefRunStatus.Aborted : AefRunStatus.Completed, ended, aborted ? "cancelled" : null);
        AefSealer.Seal(directory);
        return new(new string(name == "one" ? 'a' : 'b', 64), "quality", directory, AefRunVerifier.Verify(directory).RunHash!.Value.Value);
    }
    private static CheckpointPlanningBundle Preview(CheckpointTemplate? template = null, PlanningRunSelection[]? runs = null, AefTime? at = null) =>
        new CheckpointPlanningReader().Preview(template ?? Template(), Subject, "checkpoint:generated", "plan:generated", null, runs ?? [], at ?? At);

    [Fact]
    public void Preview_ExplicitEligibleRun_AdoptsExactBytesAndDoesNotManufactureApprovalOrAJob()
    {
        var run = Run(); var before = Directory.GetFiles(run.Directory).ToDictionary(p => p, File.ReadAllBytes);
        var bundle = Preview(runs: [run]);
        Assert.Null(bundle.Plan()); Assert.Equal("planned", (string?)bundle.Checkpoint()["state"]); Assert.Null(bundle.Checkpoint()["outcome"]);
        Assert.Equal("adopted:" + run.SourceId, (string?)bundle.Checkpoint()["lanes"]![0]!["runs"]![0]!["origin"]);
        Assert.Equal("passed", (string?)bundle.Report()["lanes"]![0]!["status"]); Assert.False((bool)bundle.Report()["decisionRecorded"]!);
        Assert.False((bool)bundle.Report()["approvalToSpend"]!); Assert.Null(AefSchemas.Reader.Validate("checkpoint", bundle.Checkpoint()));
        Assert.Equal("plan:generated", (string?)bundle.Report()["requestedPlanId"]);
        Assert.Equal("2026-11-26T12:00:00Z", (string?)bundle.Report()["lanes"]![0]!["oldestClosedAt"]);
        Assert.Equal("1", (string?)bundle.Report()["lanes"]![0]!["subjectVersion"]);
        foreach (var file in before) Assert.Equal(file.Value, File.ReadAllBytes(file.Key));
        Assert.DoesNotContain(_root, bundle.Report().ToJsonString()); Assert.False(Directory.Exists(Path.Combine(_root, "plans")));
    }

    [Fact]
    public void Preview_NoEvidence_ProducesExactMissingWorkAndDetachedOutputs()
    {
        var bundle = Preview(); Assert.NotNull(bundle.Plan());
        Assert.Equal("missing", (string?)bundle.Report()["lanes"]![0]!["status"]);
        Assert.Null(AefSchemas.Writer.Validate("checkpoint", bundle.Checkpoint())); Assert.Null(AefSchemas.Writer.Validate("run-plan", bundle.Plan()));
        var fingerprint = bundle.Fingerprint; bundle.Checkpoint()["state"] = "decided"; Array.Fill(bundle.Files()["checkpoint.json"], (byte)' ');
        Assert.Equal("planned", (string?)bundle.Checkpoint()["state"]); Assert.Equal(fingerprint, bundle.Fingerprint);
    }

    [Fact]
    public void Preview_EligibleFailedEvidence_RemainsFailedAndDoesNotRequestARerunImplicitly()
    {
        var bundle = Preview(Template("severity"), [Run(failed: true)]);
        Assert.Null(bundle.Plan()); Assert.Equal("failed", (string?)bundle.Report()["lanes"]![0]!["status"]);
        Assert.Equal("blocked", (string?)bundle.Report()["projectedDecision"]!["outcome"]);
    }

    [Theory]
    [InlineData("subject", "subject-deployment-or-rule-suite-mismatch")]
    [InlineData("deployment", "subject-deployment-or-rule-suite-mismatch")]
    [InlineData("version", "superseded-version")]
    [InlineData("suite", "template-suite-mismatch")]
    [InlineData("suite-version", "template-suite-mismatch")]
    [InlineData("mocked", "completed-live-evidence-required")]
    [InlineData("aborted", "completed-live-evidence-required")]
    [InlineData("stale", "stale")]
    [InlineData("future", "future-capture")]
    public void Preview_IneligibleExplicitRun_ExplainsRefusalAndKeepsWorkMissing(string scenario, string reason)
    {
        var run = Run(subject: scenario == "subject" ? "agent:other" : Subject.Ref, version: scenario == "version" ? "2" : "1",
            suite: scenario == "suite" ? "suite:other" : "suite:generated", suiteVersion: scenario == "suite-version" ? "2" : "1",
            mocked: scenario == "mocked", aborted: scenario == "aborted", age: scenario == "stale" ? 91 : scenario == "future" ? -1 : 0);
        var bundle = scenario == "deployment" ? new CheckpointPlanningReader().Preview(Template(), Subject with { Deployment = "deployment:required" },
            "checkpoint:generated", "plan:generated", null, [run], At) : Preview(Template(freshness: "PT90S"), [run]);
        Assert.Equal(reason, (string?)bundle.Report()["lanes"]![0]!["refusals"]![0]!["reason"]);
        Assert.Empty(bundle.Checkpoint()["lanes"]![0]!["runs"]!.AsArray()); Assert.NotNull(bundle.Plan());
    }

    [Fact]
    public void Preview_ExactFreshnessBoundary_AdoptsAtNinetySecondsAndRefusesOneNanosecondLater()
    {
        var run = Run(age: 90); var template = Template(freshness: "PT90S");
        Assert.Null(Preview(template, [run]).Plan());
        var later = Preview(template, [run], At with { Nanoseconds = 1 });
        Assert.Equal("stale", (string?)later.Report()["lanes"]![0]!["refusals"]![0]!["reason"]); Assert.NotNull(later.Plan());
    }

    [Theory]
    [InlineData("wrong-hash")]
    [InlineData("tampered")]
    [InlineData("unsealed")]
    [InlineData("excess")]
    [InlineData("unknown-lane")]
    [InlineData("duplicate")]
    public void Preview_UnverifiedOrUnboundedSelection_RefusesTheWholeCapture(string scenario)
    {
        var run = Run(); var selections = new[] { run };
        if (scenario == "wrong-hash") selections = [run with { RunHash = new string('0', 64) }];
        if (scenario == "tampered") File.AppendAllText(Path.Combine(run.Directory, "results.ndjson"), " ");
        if (scenario == "unsealed") File.Delete(Path.Combine(run.Directory, "seal.json"));
        if (scenario == "excess") selections = Enumerable.Repeat(run, 9).ToArray();
        if (scenario == "unknown-lane") selections = [run with { Lane = "unknown" }];
        if (scenario == "duplicate") selections = [run, run];
        Assert.Throws<EvidenceIndexException>(() => Preview(runs: selections));
    }

    [Fact]
    public void Store_SaveAndReopen_UsesNewImmutableIdentityAndVerifiesEveryByte()
    {
        var path = Path.Combine(_root, "plans"); var store = new CheckpointPlanningStore(path, "workspace:generated");
        Assert.False(Directory.Exists(path)); var bundle = Preview(); var guards = 0;
        var receipt = store.Save(bundle, _ => guards++); Assert.True(guards >= 3);
        Assert.Equal(bundle.Fingerprint, receipt.Fingerprint); var opened = store.Open(bundle.CheckpointId);
        Assert.Equal(bundle.Fingerprint, opened.Fingerprint);
        foreach (var file in bundle.Files()) Assert.Equal(file.Value, opened.Files()[file.Key]);
        Assert.Throws<IOException>(() => store.Save(bundle, _ => { }));
        var checkpoint = Directory.GetFiles(path, "checkpoint.json", SearchOption.AllDirectories).Single();
        File.AppendAllText(checkpoint, " "); Assert.Throws<IOException>(() => store.Open(bundle.CheckpointId));
    }

    [Fact]
    public void Store_ExistingEvidenceRootOrOtherWorkspace_RefusesWithoutEditingExistingBytes()
    {
        var run = Run(); var before = Directory.GetFileSystemEntries(run.Directory);
        var bad = new CheckpointPlanningStore(run.Directory, "workspace:generated");
        Assert.Throws<IOException>(() => bad.Save(Preview(), _ => { })); Assert.Equal(before, Directory.GetFileSystemEntries(run.Directory));
        var path = Path.Combine(_root, "plans"); new CheckpointPlanningStore(path, "workspace:one").Save(Preview(), _ => { });
        Assert.Throws<IOException>(() => new CheckpointPlanningStore(path, "workspace:two").Open("checkpoint:generated"));
    }

    [Fact]
    public void Store_CancelOrChangedAuthorityBeforePublication_LeavesNoPublishedBundle()
    {
        var path = Path.Combine(_root, "plans"); var store = new CheckpointPlanningStore(path, "workspace:generated"); var calls = 0;
        Assert.Throws<OperationCanceledException>(() => store.Save(Preview(), _ => { if (++calls == 3) throw new OperationCanceledException(); }));
        Assert.Empty(Directory.GetDirectories(path)); Assert.Throws<OperationCanceledException>(() => store.Save(Preview(), _ => { }, new(true)));
        Assert.NotNull(store.Save(Preview(), _ => { }));
    }

    [Theory]
    [InlineData(2, false, 2)]
    [InlineData(3, false, 3)]
    [InlineData(3, true, 2)]
    public void Preview_RequiredRunCount_GeneratesDistinctCanonicalPlansForOnlyMissingRuns(int needed, bool adoptOne, int expectedPlans)
    {
        var recipe = Template().ToJson(); recipe["lanes"]![0]!["rule"]!["runs"] = needed;
        var template = new CheckpointTemplateReader().Read(Encoding.UTF8.GetBytes(recipe.ToJsonString()));
        var bundle = Preview(template, adoptOne ? [Run()] : []);
        Assert.Equal(expectedPlans, bundle.Plans().Count); Assert.Equal(expectedPlans, (int)bundle.Report()["plannedRunCount"]!);
        Assert.Equal(expectedPlans, bundle.Plans().Select(p => (string)p["planId"]!).Distinct().Count());
        foreach (var plan in bundle.Plans()) { Assert.Single(plan["suites"]!.AsArray()); Assert.Null(AefSchemas.Writer.Validate("run-plan", plan)); }
        var store = new CheckpointPlanningStore(Path.Combine(_root, "plans"), "workspace:generated");
        store.Save(bundle, _ => { }); Assert.Equal(bundle.Fingerprint, store.Open(bundle.CheckpointId).Fingerprint);
        Assert.Equal(expectedPlans, store.Open(bundle.CheckpointId).Plans().Count);
    }

    [Fact]
    public void Preview_RequirementBeyondBoundedPlanningCapacity_RefusesInsteadOfReturningAnIncompletePlan()
    {
        var recipe = Template().ToJson(); recipe["lanes"]![0]!["rule"]!["runs"] = 9;
        var template = new CheckpointTemplateReader().Read(Encoding.UTF8.GetBytes(recipe.ToJsonString()));
        Assert.Equal("planning-run-count-limit", Assert.Throws<EvidenceIndexException>(() => Preview(template)).Code);
    }

    [Fact]
    public void Preview_TwoSourceCopiesOfOneRun_DoNotSatisfyATwoRunRequirement()
    {
        var recipe = Template().ToJson(); recipe["lanes"]![0]!["rule"]!["runs"] = 2;
        var template = new CheckpointTemplateReader().Read(Encoding.UTF8.GetBytes(recipe.ToJsonString())); var run = Run();
        var duplicate = run with { SourceId = new string('b', 64) }; var bundle = Preview(template, [run, duplicate]);
        Assert.Single(bundle.Checkpoint()["lanes"]![0]!["runs"]!.AsArray()); Assert.Single(bundle.Plans());
        Assert.Equal("duplicate-run", (string?)bundle.Report()["lanes"]![0]!["refusals"]![0]!["reason"]);
    }

    [Fact]
    public void Store_CancellationRequestedByFinalGuard_RefusesBeforeMoveAndPreservesExistingDecidedBytes()
    {
        var path = Path.Combine(_root, "plans"); var store = new CheckpointPlanningStore(path, "workspace:generated");
        using var cancellation = new CancellationTokenSource(); var calls = 0;
        Assert.Throws<OperationCanceledException>(() => store.Save(Preview(), _ => { if (++calls == 3) cancellation.Cancel(); }, cancellation.Token));
        Assert.Empty(Directory.GetDirectories(path)); store.Save(Preview(), _ => { });
        var checkpoint = Directory.GetFiles(path, "checkpoint.json", SearchOption.AllDirectories).Single();
        var frozen = "GENERATED decided sentinel, deliberately not a valid draft"; File.WriteAllText(checkpoint, frozen);
        Assert.Throws<IOException>(() => store.Save(Preview(), _ => { })); Assert.Equal(frozen, File.ReadAllText(checkpoint));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Globalization;
using System.Text.Json.Nodes;
using AgentEval.Cli;
using AgentEval.Cli.Commands;
using AgentEval.Indexing;
using AgentEval.MissionControl.Core;
using AgentEval.Results;
using AgentEval.Results.Integrity;
using AgentEval.Results.Requirements;
using AgentEval.Results.Signatures;

namespace AgentEval.Tests.Cli;

// Generated labelled protocol evidence through the existing writer and real SQLite;
// these are executable CLI/service checks, not provider or native UI acceptance.
public sealed partial class EvidenceCommandTests
{
    private sealed class LocalDecisionClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse(At, CultureInfo.InvariantCulture).AddMinutes(1);
    }
    private sealed record DecisionFixture(DecideCommand.IndexedSelection Selection, string RunHash, string Snapshot, string ResultId, string Directory);

    private DecisionFixture IndexedDecision(string name = "local-decision")
    {
        var run = WriteRun(name);
        var graph = new LineageQueryService(new SqliteEvidenceSourceLookup(new() { DatabasePath = Database }), new AefLineageReader(), [Root])
            .Read(new(run.Id, AefTime.Parse(At))).Data!;
        return new(new()
        {
            Index = Database, RootIds = [Root.RootId], RootPaths = [Root.Directory], SourceId = run.Id,
            ExpectedInstance = graph.Binding.IndexInstanceId, ExpectedGeneration = graph.Binding.IndexGeneration,
            Subject = "agent:query", Version = "git:exact", At = At
        }, graph.Binding.RunHash, graph.Graph.SnapshotDigest, run.ResultId, run.Directory);
    }
    private static Dictionary<string, string> DecisionFiles(string path) => Directory.GetFiles(path, "*", SearchOption.AllDirectories)
        .ToDictionary(p => Path.GetRelativePath(path, p), p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));
    private static void SameDecisionFiles(Dictionary<string, string> before, string path) =>
        Assert.Equal(before.OrderBy(x => x.Key), DecisionFiles(path).OrderBy(x => x.Key));
    private static (int Exit, JsonNode? Json, string Error) RunIndexedDecision(DecisionFixture fixture, string kind = "approve", bool preview = true,
        string? requirement = null, string? policy = null, string? expectedPolicy = null, string? key = null, string? directory = null,
        CancellationToken cancellationToken = default)
    {
        var output = new StringWriter(); var error = new StringWriter();
        var exit = DecideCommand.Run(directory, kind, "local-reviewer", "Review generated protocol evidence", true, output, error, new LocalDecisionClock(),
            result: requirement is not null || kind == "accept_baseline" ? null : fixture.ResultId,
            requirement: requirement, expires: kind == "waive" ? "2026-10-03T16:00:00Z" : null,
            state: kind is "override" or "adjudicate" ? "warn" : null, keyPath: key, preview: preview,
            expectedRunHash: fixture.RunHash, expectedSnapshotDigest: fixture.Snapshot, policyPath: policy,
            expectedPolicyDigest: expectedPolicy ?? RequirementEvidenceReader.PolicyDigest(null), indexed: fixture.Selection,
            cancellationToken: cancellationToken);
        return (exit, output.ToString().Length == 0 ? null : JsonNode.Parse(output.ToString()), error.ToString());
    }

    [Theory]
    [InlineData("approve")] [InlineData("reject")] [InlineData("override")] [InlineData("adjudicate")]
    [InlineData("acknowledge")] [InlineData("accept_baseline")] [InlineData("waive")]
    public void DecideIndexed_EveryAction_PreviewIsReadOnlyAndRecordRetainsExactSelection(string kind)
    {
        var fixture = IndexedDecision(); var before = DecisionFiles(fixture.Directory); var index = File.ReadAllBytes(Database);
        var preview = RunIndexedDecision(fixture, kind); Assert.Equal(ExitCodes.Success, preview.Exit); Assert.True((bool)preview.Json!["preview"]!);
        SameDecisionFiles(before, fixture.Directory); Assert.Equal(index, File.ReadAllBytes(Database));
        Assert.Equal(fixture.Selection.SourceId, (string?)preview.Json["selection"]!["sourceId"]);
        Assert.Equal(fixture.Selection.ExpectedInstance, (string?)preview.Json["selection"]!["indexInstanceId"]);
        Assert.Equal(fixture.Selection.ExpectedGeneration, (long?)preview.Json["selection"]!["indexGeneration"]);
        Assert.Equal("agent:query", (string?)preview.Json["selection"]!["subject"]);
        Assert.Equal("git:exact", (string?)preview.Json["selection"]!["version"]); Assert.Equal(At, (string?)preview.Json["selection"]!["at"]);
        Assert.DoesNotContain(_temporary, preview.Json.ToJsonString());
        var record = RunIndexedDecision(fixture, kind, preview: false); Assert.Equal(ExitCodes.Success, record.Exit);
        Assert.Equal(kind, (string?)record.Json!["kind"]); Assert.Equal(fixture.RunHash, (string?)record.Json["runHash"]);
        Assert.True(JsonNode.DeepEquals(preview.Json["selection"], record.Json["selection"])); Assert.True((bool)record.Json["sourceStillCurrent"]!);
        Assert.Equal(index, File.ReadAllBytes(Database));
        var after = DecisionFiles(fixture.Directory); foreach (var f in before) Assert.Equal(f.Value, after[f.Key]);
        // Raw AEF assurance describes all verified events. A native as-of query
        // must separately show a future declaration without applying its effects.
        var lineage = new LineageQueryService(new SqliteEvidenceSourceLookup(new() { DatabasePath = Database }), new AefLineageReader(), [Root]);
        var past = lineage.Read(new(fixture.Selection.SourceId!, AefTime.Parse(At))).Data!.Graph;
        Assert.False(Assert.Single(past.Decisions).IncludedAtViewTime);
        var later = lineage.Read(new(fixture.Selection.SourceId!, AefTime.Parse("2026-10-02T16:02:00Z"))).Data!.Graph;
        Assert.True(Assert.Single(later.Decisions).IncludedAtViewTime);
        if (kind is "override" or "adjudicate")
        {
            Assert.Equal("failed", Assert.Single(past.Results).EffectiveState);
            Assert.Equal("warn", Assert.Single(later.Results).EffectiveState);
        }
        if (kind is "approve" or "reject")
        {
            var details = new ResultDetailQueryService(new SqliteEvidenceSourceLookup(new() { DatabasePath = Database }), new AefResultDetailReader(), [Root]);
            Assert.Empty(details.Result(fixture.Selection.SourceId!, fixture.ResultId, AefTime.Parse(At)).Data!.Result.Reviews);
            Assert.Single(details.Result(fixture.Selection.SourceId!, fixture.ResultId, AefTime.Parse("2026-10-02T16:02:00Z")).Data!.Result.Reviews);
        }
        Assert.Equal(ExitCodes.TestFailure, RunIndexedDecision(fixture, kind, preview: false).Exit);
        SameDecisionFiles(after, fixture.Directory);
    }

    [Theory]
    [InlineData("subject")] [InlineData("version")] [InlineData("instance")] [InlineData("generation")]
    [InlineData("source")] [InlineData("root")]
    public void DecideIndexed_ChangedSelection_RefusesWithoutWriting(string field)
    {
        var fixture = IndexedDecision(); var before = DecisionFiles(fixture.Directory);
        var selector = field switch
        {
            "subject" => fixture.Selection with { Subject = "agent:other" },
            "version" => fixture.Selection with { Version = "git:other" },
            "instance" => fixture.Selection with { ExpectedInstance = "other" },
            "generation" => fixture.Selection with { ExpectedGeneration = fixture.Selection.ExpectedGeneration + 1 },
            "source" => fixture.Selection with { SourceId = new string('a', 64) },
            _ => fixture.Selection with { RootIds = ["not-allowed"] }
        };
        var result = RunIndexedDecision(fixture with { Selection = selector }, preview: false);
        Assert.NotEqual(ExitCodes.Success, result.Exit); Assert.Null(result.Json); SameDecisionFiles(before, fixture.Directory);
        Assert.DoesNotContain(_temporary, result.Error);
    }

    [Theory] [InlineData("run")] [InlineData("snapshot")] [InlineData("policy")]
    public void DecideIndexed_ChangedInspectedBytesOrAuthority_RefusesBeforeAppend(string axis)
    {
        var fixture = IndexedDecision(); var before = DecisionFiles(fixture.Directory);
        var request = axis == "run" ? fixture with { RunHash = new string('a', 64) }
            : axis == "snapshot" ? fixture with { Snapshot = new string('b', 64) } : fixture;
        var result = RunIndexedDecision(request, preview: false, expectedPolicy: axis == "policy" ? new string('c', 64) : null);
        Assert.Equal(ExitCodes.TestFailure, result.Exit); Assert.Null(result.Json); SameDecisionFiles(before, fixture.Directory);
    }

    [Fact]
    public void DecideIndexed_ReplacedIndexGeneration_RefusesWithoutRetargeting()
    {
        var fixture = IndexedDecision(); var before = DecisionFiles(fixture.Directory); _ = WriteRun("new-source");
        var result = RunIndexedDecision(fixture, preview: false); Assert.Equal(ExitCodes.TestFailure, result.Exit);
        SameDecisionFiles(before, fixture.Directory); Assert.Contains("selection-changed", result.Error);
    }

    [Fact]
    public void DecideIndexed_MissingIndex_DoesNotInitializeStorage()
    {
        Directory.CreateDirectory(Root.Directory);
        var fixture = new DecisionFixture(new()
        {
            Index = Database, RootIds = [Root.RootId], RootPaths = [Root.Directory], SourceId = new string('a', 64),
            ExpectedInstance = "unit", ExpectedGeneration = 0, Subject = "agent:query", Version = "git:exact", At = At
        }, new string('b', 64), new string('c', 64), "result", Root.Directory);
        Assert.Equal(ExitCodes.TestFailure, RunIndexedDecision(fixture).Exit); Assert.False(File.Exists(Database));
        Assert.Empty(Directory.GetFiles(_temporary, "*", SearchOption.AllDirectories));
    }

    [Theory] [InlineData("instance")] [InlineData("generation")] [InlineData("roots")] [InlineData("index")] [InlineData("time")]
    public void DecideIndexed_IncompleteOrAmbiguousConfiguration_IsAUsageError(string field)
    {
        var fixture = IndexedDecision(); var before = DecisionFiles(fixture.Directory);
        var selector = field switch
        {
            "instance" => fixture.Selection with { ExpectedInstance = null },
            "generation" => fixture.Selection with { ExpectedGeneration = null },
            "roots" => fixture.Selection with { RootPaths = [] },
            "index" => fixture.Selection with { Index = "relative.sqlite" },
            _ => fixture.Selection with { At = null }
        };
        Assert.Equal(ExitCodes.UsageError, RunIndexedDecision(fixture with { Selection = selector }, preview: false).Exit);
        Assert.Equal(ExitCodes.UsageError, RunIndexedDecision(fixture, directory: fixture.Directory).Exit);
        SameDecisionFiles(before, fixture.Directory);
    }

    [Fact]
    public void DecideIndexed_UnknownRequirementAndChangedCatalogue_RefuseWithoutChangingEvidence()
    {
        var fixture = IndexedDecision(); var before = DecisionFiles(fixture.Directory);
        Assert.Equal(ExitCodes.TestFailure, RunIndexedDecision(fixture, "waive", preview: false, requirement: "team:quality").Exit);
        var catalogue = Path.Combine(_temporary, "decision-catalogue.json");
        File.WriteAllText(catalogue, """{"schemaVersion":"1.0","requirements":[{"id":"team:quality","selector":{"lane":"quality","metric":"m","path":"quality"},"acceptance":{"kind":"threshold","operator":">=","value":0.8},"aggregation":{"kind":"all","missing":"not_measured"},"freshnessSeconds":86400}]}""");
        var digest = new RequirementCatalogueReader().Read(File.ReadAllBytes(catalogue)).Digest;
        fixture = fixture with { Selection = fixture.Selection with { Catalogue = catalogue, ExpectedCatalogue = digest } };
        File.AppendAllText(catalogue, " ");
        Assert.Equal(ExitCodes.TestFailure, RunIndexedDecision(fixture, "waive", preview: false, requirement: "team:quality").Exit);
        SameDecisionFiles(before, fixture.Directory);
    }

    [Fact]
    public void DecideIndexed_UnsignedKnownRequirement_PreservesMissingWaiverAuthorityAndMeasuredValue()
    {
        var fixture = IndexedDecision(); var catalogue = Path.Combine(_temporary, "decision-catalogue.json");
        File.WriteAllText(catalogue, """{"schemaVersion":"1.0","requirements":[{"id":"team:quality","selector":{"lane":"quality","metric":"m","path":"quality"},"acceptance":{"kind":"threshold","operator":">=","value":0.8},"aggregation":{"kind":"all","missing":"not_measured"},"freshnessSeconds":86400}]}""");
        var digest = new RequirementCatalogueReader().Read(File.ReadAllBytes(catalogue)).Digest;
        fixture = fixture with { Selection = fixture.Selection with { Catalogue = catalogue, ExpectedCatalogue = digest } };
        var preview = RunIndexedDecision(fixture, "waive", requirement: "team:quality"); Assert.Equal(ExitCodes.Success, preview.Exit);
        Assert.False((bool)preview.Json!["expectedRequirementWaiverAuthorized"]!);
        Assert.Equal(digest, (string?)preview.Json["selection"]!["catalogueDigest"]);
        var recorded = RunIndexedDecision(fixture, "waive", preview: false, requirement: "team:quality"); Assert.Equal(ExitCodes.Success, recorded.Exit);
        Assert.False((bool)recorded.Json!["requirementWaiverAuthorized"]!);
        var status = Run(Request("requirements", fixture.Selection.SourceId) with
        { Catalogue = catalogue, ExpectedCatalogue = digest, Subject = "agent:query", Version = "git:exact", At = "2026-10-02T16:02:00Z" });
        Assert.Equal("not_met", (string?)status.Json["data"]!["requirements"]![0]!["status"]);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public void DecideIndexed_SignedRequirement_SeparatesClaimFromVerifiedScopedAuthority(bool trusted)
    {
        var fixture = IndexedDecision(); var catalogue = Path.Combine(_temporary, "signed-decision-catalogue.json");
        File.WriteAllText(catalogue, """{"schemaVersion":"1.0","requirements":[{"id":"team:quality","selector":{"lane":"quality","metric":"m","path":"quality"},"acceptance":{"kind":"threshold","operator":">=","value":0.8},"aggregation":{"kind":"all","missing":"not_measured"},"freshnessSeconds":86400}]}""");
        fixture = fixture with { Selection = fixture.Selection with
        { Catalogue = catalogue, ExpectedCatalogue = new RequirementCatalogueReader().Read(File.ReadAllBytes(catalogue)).Digest } };
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256); // DevSkim: ignore DS440100 — AEF requires P-256 and the test generates a fresh key.
        var keyPath = Path.Combine(_temporary, "test-key.pem"); File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
        var policy = trusted ? new TrustPolicy([new TrustedKey("local-reviewer", PublicKeyInfo.FromPem(key.ExportSubjectPublicKeyInfoPem()), ["requirements:waive:team:quality"])]) : TrustPolicy.Empty;
        var policyPath = Path.Combine(_temporary, "test-policy.json"); File.WriteAllText(policyPath, policy.ToJson().ToJsonString());
        var digest = RequirementEvidenceReader.PolicyDigest(policy);
        var preview = RunIndexedDecision(fixture, "waive", requirement: "team:quality", key: keyPath, policy: policyPath, expectedPolicy: digest);
        Assert.Equal(ExitCodes.Success, preview.Exit); Assert.Equal("signed", (string?)preview.Json!["assurance"]);
        Assert.Equal(trusted, (bool)preview.Json["expectedRequirementWaiverAuthorized"]!);
        var record = RunIndexedDecision(fixture, "waive", preview: false, requirement: "team:quality", key: keyPath, policy: policyPath, expectedPolicy: digest);
        Assert.Equal(ExitCodes.Success, record.Exit); Assert.Equal(trusted, (bool)record.Json!["identityVerified"]!);
        Assert.Equal(trusted, (bool)record.Json["requirementWaiverAuthorized"]!);
        Assert.Equal(trusted ? "signed" : "self-attested", (string?)record.Json["verifiedAssurance"]);
        Assert.DoesNotContain("PRIVATE KEY", record.Json.ToJsonString()); Assert.DoesNotContain(keyPath, record.Json.ToJsonString());
    }

    [Fact]
    public void DecideIndexed_BlockedSeal_RetainsTheTailAndRefusesRetry()
    {
        var fixture = IndexedDecision(); var before = DecisionFiles(fixture.Directory);
        Directory.CreateDirectory(Path.Combine(fixture.Directory, "overlays", "seal-0001.json"));
        var result = RunIndexedDecision(fixture, preview: false); Assert.Equal(ExitCodes.TestFailure, result.Exit);
        Assert.Contains("incomplete", result.Error); Assert.Null(result.Json);
        var after = DecisionFiles(fixture.Directory); foreach (var f in before) Assert.Equal(f.Value, after[f.Key]);
        Assert.Single(File.ReadAllLines(Path.Combine(fixture.Directory, "overlays", "events.ndjson")));
        Assert.Equal(ExitCodes.TestFailure, RunIndexedDecision(fixture, preview: false).Exit); SameDecisionFiles(after, fixture.Directory);
    }

    [Theory] [InlineData("relative")] [InlineData("malformed")] [InlineData("oversized")]
    public void DecideIndexed_InvalidPolicy_RefusesWithoutExposingPathsOrChangingEvidence(string kind)
    {
        var fixture = IndexedDecision(); var before = DecisionFiles(fixture.Directory);
        var path = kind == "relative" ? "policy.json" : Path.Combine(_temporary, "invalid-policy.json");
        if (kind == "malformed") File.WriteAllText(path, "not-json");
        if (kind == "oversized") File.WriteAllText(path, new string('x', (1 << 20) + 1));
        var result = RunIndexedDecision(fixture, preview: false, policy: path);
        Assert.Equal(ExitCodes.UsageError, result.Exit); Assert.Null(result.Json);
        Assert.DoesNotContain(path, result.Error); SameDecisionFiles(before, fixture.Directory);
    }

    [Fact]
    public void DecideIndexed_CancelledBeforePreview_LeavesEvidenceUnchanged()
    {
        var fixture = IndexedDecision(); var before = DecisionFiles(fixture.Directory);
        Assert.ThrowsAny<OperationCanceledException>(() => RunIndexedDecision(fixture, preview: false, cancellationToken: new(true)));
        SameDecisionFiles(before, fixture.Directory);
    }

    [Fact]
    public void DecideIndexed_RealCommandOptions_ParseWithNoPositionalDirectory()
    {
        var fixture = IndexedDecision(); var s = fixture.Selection;
        var args = new[] { "--index", Database, "--root-id", Root.RootId, "--root-path", Root.Directory, "--source-id", s.SourceId!,
            "--expect-instance", s.ExpectedInstance!, "--expect-generation", s.ExpectedGeneration!.Value.ToString(CultureInfo.InvariantCulture),
            "--subject", s.Subject!, "--version", s.Version!, "--at", At, "--expect-run-hash", fixture.RunHash,
            "--expect-snapshot", fixture.Snapshot, "--expect-policy", RequirementEvidenceReader.PolicyDigest(null),
            "--kind", "approve", "--by", "local-reviewer", "--reason", "Review protocol evidence", "--preview", "--json" };
        Assert.Empty(DecideCommand.Create().Parse(args).Errors);
    }
}

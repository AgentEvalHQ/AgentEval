// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Checkpoints;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class SuiteQueryServiceTests
{
    private static CheckpointTemplate PlanningTemplate() => new CheckpointTemplateReader().Read(Encoding.UTF8.GetBytes("""
        {"schemaVersion":"1.0","ref":"template:generated-planning","version":"1",
         "description":"GENERATED local protocol configuration, not provider evidence",
         "lanes":[{"lane":"quality","rule":{"kind":"evidence-present","runs":1},"runs":[],"blocking":true}],
         "ruleSources":{"quality":{"ref":"policy:generated-planning","version":"1"}},
         "suites":[{"ref":"bench:query","version":"1","lane":"quality"}],
         "execution":{"contentCapture":"off","targetMode":"live","isolation":"process","provider":"local"},
         "limits":{"maxUsd":1,"cases":4,"timeout":"PT90S"}}
        """));
    private static readonly AefTime PlanningAt = AefTime.Parse("2026-11-26T12:00:00.000000001Z");
    private CheckpointPlanningService PlanningService(IEvidenceSourceLookup? lookup = null, Action<CancellationToken>? guard = null,
        IReadOnlyList<PlanningSubjectAlias>? aliases = null) => new(lookup ?? new SqliteEvidenceSourceLookup(Options), [Root],
            new Dictionary<string, CheckpointTemplate> { ["release"] = PlanningTemplate() }, new CheckpointPlanningReader(),
            new CheckpointPlanningStore(Path.Combine(_root, "plans"), "workspace:generated"), new string('d', 64), guard ?? (_ => { }), aliases: aliases);
    private static CheckpointPlanningRequest PlanningRequest(params PlanningEvidenceSelection[] selections) =>
        new("release", "agent:query", "1", "checkpoint:generated-planning", "plan:generated-planning", PlanningAt, selections);
    private PlanningEvidenceSelection PlanningSelection(string id)
    {
        var selected = new SqliteEvidenceSourceLookup(Options).Find(id)!;
        return new(id, "quality", new(selected.InstanceId, selected.Generation, selected.Run!.RunHash!));
    }

    [Fact]
    public void Planning_UnconfiguredAndCancelled_PreserveTypedAbsence()
    {
        var service = new CheckpointPlanningService();
        Assert.Equal(QueryState.NotConfigured, service.Preview(PlanningRequest()).State);
        Assert.Equal(QueryState.NotConfigured, service.Save(null!).State);
        Assert.Equal(QueryState.NotConfigured, service.Open("checkpoint:absent").State);
        Assert.Throws<OperationCanceledException>(() => service.Preview(PlanningRequest(), new(true)));
    }

    [Fact]
    public void Planning_ActualIndexedSelection_PreviewIsPureAndSaveReopensExactArtifacts()
    {
        using var writer = Writer(); writer.BindRoots([Root]); var id = WriteDefinition(writer, "planning-real-protocol", true, false);
        var request = PlanningRequest(PlanningSelection(id)); var service = PlanningService();
        var preview = service.Preview(request); Assert.Equal(QueryState.Available, preview.State);
        Assert.False(Directory.Exists(Path.Combine(_root, "plans"))); Assert.Null(preview.Data!.Bundle.Plan());
        Assert.Equal("1", preview.Data.Subject.Version); Assert.Null(preview.Data.Subject.ResolvedFrom);
        Assert.Equal(preview.Data.AuthorityDigest, (string?)preview.Data.Bundle.Report()["authorityDigest"]);
        var provenance = preview.Data.Bundle.Report()["sources"]![0]!;
        Assert.Equal(request.Evidence[0].Binding.IndexInstanceId, (string?)provenance["indexInstanceId"]);
        Assert.Equal(request.Evidence[0].Binding.IndexGeneration, (long)provenance["indexGeneration"]!);
        Assert.Equal("1", (string?)provenance["subject"]!["version"]); Assert.NotNull(provenance["endedAt"]);
        var saved = service.Save(preview.Data); Assert.Equal(QueryState.Available, saved.State); Assert.True(saved.Data!.ContextStillCurrent);
        var reopened = service.Open(request.CheckpointId, saved.Data.Receipt.Fingerprint);
        Assert.Equal(QueryState.Available, reopened.State); Assert.Equal(preview.Data.Bundle.Fingerprint, reopened.Data!.Fingerprint);
        Assert.Equal(CheckpointPlanningRequestJson.Write(request), CheckpointPlanningRequestJson.Write(CheckpointPlanningRequestJson.ReadSaved(reopened.Data)));
        Assert.Equal(QueryState.Unavailable, service.Save(preview.Data).State);
        Assert.Equal(QueryState.StaleCursor, service.Open(request.CheckpointId, new string('0', 64)).State);
    }

    [Fact]
    public void Planning_ConfiguredAlias_RecordsRequestedAndExactResolutionOnceAndRefusesUnconfiguredLatest()
    {
        using var writer = Writer(); writer.BindRoots([Root]);
        var request = PlanningRequest() with { RequestedVersion = "latest" };
        Assert.Equal(QueryState.InvalidRequest, PlanningService().Preview(request).State);
        var service = PlanningService(aliases: [new("agent:query", "latest", new() { Ref = "agent:query", Version = "git:exact-generated" })]);
        var preview = service.Preview(request).Data!;
        Assert.Equal("git:exact-generated", preview.Subject.Version); Assert.Equal("latest", preview.Subject.ResolvedFrom);
        Assert.Equal(PlanningAt, preview.Subject.ResolvedAt);
        Assert.Equal(QueryState.Available, service.Save(preview).State);
        var opened = service.Open(request.CheckpointId).Data!.Checkpoint();
        Assert.Equal("latest", (string?)opened["subject"]!["resolvedFrom"]);
        Assert.Equal(PlanningAt.ToString(), (string?)opened["subject"]!["resolvedAt"]);
    }

    [Fact]
    public void Planning_ChangedHostAuthorityOrForeignPreview_CannotPublish()
    {
        using var writer = Writer(); writer.BindRoots([Root]); var valid = true;
        var service = PlanningService(guard: _ => { if (!valid) throw new EvidenceIndexException("authority-changed"); });
        var preview = service.Preview(PlanningRequest()).Data!; valid = false;
        Assert.NotEqual(QueryState.Available, service.Save(preview).State); Assert.False(Directory.Exists(Path.Combine(_root, "plans")));
        valid = true; Assert.Equal(QueryState.InvalidRequest, PlanningService().Save(preview).State);
    }

    [Fact]
    public void Planning_ChangedIndexOrTamperedSource_RefusesUseTimeAdoptionAndSave()
    {
        using var writer = Writer(); writer.BindRoots([Root]); var id = WriteDefinition(writer, "planning-source", true, false);
        var service = PlanningService(); var request = PlanningRequest(PlanningSelection(id)); var preview = service.Preview(request).Data!;
        WriteDefinition(writer, "another-source", true, false);
        Assert.Equal(QueryState.StaleCursor, service.Save(preview).State); Assert.Equal(QueryState.StaleCursor, service.Preview(request).State);
        var current = PlanningRequest(PlanningSelection(id)); var next = service.Preview(current).Data!;
        File.AppendAllText(Path.Combine(Root.Directory, "planning-source", "results.ndjson"), " ");
        Assert.Equal(QueryState.Unavailable, service.Save(next).State); Assert.False(Directory.Exists(Path.Combine(_root, "plans")));
    }

    [Fact]
    public void Planning_ChangingLookupOrMalformedBoundedSelection_NeverReturnsAPartialPreview()
    {
        using var writer = Writer(); writer.BindRoots([Root]); var first = WriteDefinition(writer, "planning-first", true, false);
        var second = WriteDefinition(writer, "planning-second", true, false); var selection = PlanningSelection(first);
        var changed = PlanningService(new ChangingLookup(new SqliteEvidenceSourceLookup(Options))).Preview(PlanningRequest(selection, PlanningSelection(second)));
        Assert.Equal(QueryState.StaleCursor, changed.State); Assert.Null(changed.Data);
        Assert.Equal(QueryState.InvalidRequest, PlanningService().Preview(PlanningRequest(selection with { SourceId = "malformed" })).State);
        Assert.Equal(QueryState.InvalidRequest, PlanningService().Preview(PlanningRequest() with { TemplateId = "" }).State);
        var excess = PlanningRequest(Enumerable.Repeat(selection, 9).ToArray()); Assert.Equal(QueryState.InvalidRequest, PlanningService().Preview(excess).State);
    }

    [Fact]
    public void Planning_CallerMutatesEvidenceList_ReviewedCapabilityRetainsItsOriginalSelection()
    {
        using var writer = Writer(); writer.BindRoots([Root]); var id = WriteDefinition(writer, "planning-frozen", true, false);
        var selected = new List<PlanningEvidenceSelection> { PlanningSelection(id) };
        var request = PlanningRequest() with { Evidence = selected }; var service = PlanningService(); var preview = service.Preview(request).Data!;
        selected.Clear(); Assert.Equal(QueryState.Available, service.Save(preview).State);
        Assert.Single(preview.Bundle.Checkpoint()["lanes"]![0]!["runs"]!.AsArray());
    }

    [Fact]
    public void Planning_ContextAndCancellationChangeAfterPublication_PreservesKnownDurableReceipt()
    {
        using var writer = Writer(); writer.BindRoots([Root]); using var cancellation = new CancellationTokenSource(); var current = true;
        var store = new AfterPlanningStore(new CheckpointPlanningStore(Path.Combine(_root, "plans"), "workspace:generated"),
            () => { current = false; cancellation.Cancel(); });
        var service = new CheckpointPlanningService(new SqliteEvidenceSourceLookup(Options), [Root],
            new Dictionary<string, Results.Checkpoints.CheckpointTemplate> { ["release"] = PlanningTemplate() }, new CheckpointPlanningReader(), store,
            new string('d', 64), _ => { if (!current) throw new EvidenceIndexException("authority-changed"); });
        var preview = service.Preview(PlanningRequest()).Data!; var result = service.Save(preview, cancellation.Token);
        Assert.Equal(QueryState.Available, result.State); Assert.False(result.Data!.ContextStillCurrent);
        Assert.Equal(preview.Bundle.Fingerprint, store.Open(preview.Bundle.CheckpointId).Fingerprint);
        Assert.True(cancellation.IsCancellationRequested);
    }

    private sealed class AfterPlanningStore(ICheckpointPlanningStore inner, Action afterPublication) : ICheckpointPlanningStore
    {
        public CheckpointPlanningReceipt Save(CheckpointPlanningBundle bundle, Action<CancellationToken> guard, CancellationToken token = default)
        { var receipt = inner.Save(bundle, guard, token); afterPublication(); return receipt; }
        public CheckpointPlanningBundle Open(string id, CancellationToken token = default) => inner.Open(id, token);
    }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text;
using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Requirements;
using AgentEval.Results.Signatures;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.MissionControl.Core.Tests;

// Generated protocol fixtures through the existing native writer and real SQLite index; no provider calls.
public sealed partial class ComparisonQueryServiceTests
{
    private sealed class DecisionClock : TimeProvider
    { public override DateTimeOffset GetUtcNow() => new(2026,11,25,12,1,0,TimeSpan.Zero); }
    private DecisionCommandService Decisions(IAefDecisionJournal? journal=null,ISuiteIdentityReader? identity=null,EvidenceIndexRoot[]? roots=null) =>
        new(new SqliteEvidenceSourceLookup(Options),identity??new SuiteIdentityReader(),journal??new AefDecisionJournal(clock:new DecisionClock()),roots??[Root]);
    private DecisionPreviewRequest DecisionRequest((string Id,string Directory) run,string name,AefOverlayKind kind=AefOverlayKind.Approve)
    {
        var graph=Lineage().Read(new(run.Id,ViewAt)).Data!;var target=graph.Graph.Results.First(r=>r.Path=="case");
        return new(new(run.Id,graph.Binding,new("agent:unit","prompt:"+name),ViewAt),graph.Graph.SnapshotDigest,new()
        {Kind=kind,Target=new(){Result=target.ResultId},Identity="local-reviewer",Reason="Review generated protocol evidence",
            State=kind is AefOverlayKind.Override or AefOverlayKind.Adjudicate?AefState.Warn:null,
            Expires=kind==AefOverlayKind.Waive?AefTime.Parse("2026-11-26T12:00:00Z"):null});
    }
    private static Dictionary<string,string> DecisionHashes(string directory)=>Directory.GetFiles(directory,"*",SearchOption.AllDirectories)
        .ToDictionary(p=>Path.GetRelativePath(directory,p),p=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))),StringComparer.Ordinal);
    private static void SameDecisionFiles(Dictionary<string,string> before,string directory)=>Assert.Equal(before.OrderBy(p=>p.Key),DecisionHashes(directory).OrderBy(p=>p.Key));

    [Fact]
    public void Decisions_UnconfiguredAndCancellation_ReturnExplicitStatesWithoutCreatingStorage()
    {
        Assert.Equal(QueryState.NotConfigured,new DecisionCommandService().Preview(null!).State);
        Assert.Equal(QueryState.NotConfigured,new DecisionCommandService().Record(null!).State);
        Assert.ThrowsAny<OperationCanceledException>(()=>new DecisionCommandService().Preview(null!,new(true)));
        Assert.Equal(QueryState.InvalidRequest,Decisions().Preview(null!).State);
    }

    [Theory]
    [InlineData(AefOverlayKind.Approve)] [InlineData(AefOverlayKind.Reject)] [InlineData(AefOverlayKind.Override)]
    [InlineData(AefOverlayKind.Adjudicate)] [InlineData(AefOverlayKind.Acknowledge)] [InlineData(AefOverlayKind.AcceptBaseline)] [InlineData(AefOverlayKind.Waive)]
    public void Decisions_EveryAction_BindsExactSourceAndPreservesPastViewAndBaseBytes(AefOverlayKind kind)
    {
        var run=Write("decision");var request=DecisionRequest(run,"decision",kind);var service=Decisions();var before=DecisionHashes(run.Directory);
        var proposed=service.Preview(request);Assert.Equal(QueryState.Available,proposed.State);SameDecisionFiles(before,run.Directory);
        var text=QueryReportJson.Encode(proposed.Data!).ToJsonString();Assert.DoesNotContain(_temporary,text);Assert.DoesNotContain("secret definition body",text);
        var recorded=service.Record(proposed.Data!);Assert.Equal(QueryState.Available,recorded.State);Assert.True(recorded.Data!.SourceStillCurrent);
        Assert.Equal(request.Selection,recorded.Data.Selection);Assert.Equal(request.Selection.Binding.RunHash,recorded.Data.Receipt.RunHash);
        var now=DecisionHashes(run.Directory);foreach(var f in before)Assert.Equal(f.Value,now[f.Key]);
        var originalTime=Lineage().Read(new(run.Id,ViewAt)).Data!.Graph;
        Assert.False(Assert.Single(originalTime.Decisions).IncludedAtViewTime);
        var later=Lineage().Read(new(run.Id,AefTime.Parse("2026-11-25T12:02:00Z"))).Data!.Graph;
        Assert.True(Assert.Single(later.Decisions).IncludedAtViewTime);
        Assert.Equal("self-attested",recorded.Data.Receipt.VerifiedAssurance);
        var after=DecisionHashes(run.Directory);Assert.Equal(QueryState.StaleCursor,service.Record(proposed.Data!).State);SameDecisionFiles(after,run.Directory);
    }

    [Theory] [InlineData("subject")] [InlineData("version")]
    public void Decisions_WrongDeclaredSubjectOrVersion_RefusesWithoutChangingEvidence(string axis)
    {
        var run=Write("exact");var request=DecisionRequest(run,"exact");var before=DecisionHashes(run.Directory);
        var subject=axis=="subject"?new RequirementSubject("agent:other",request.Selection.Subject.Version):request.Selection.Subject with{Version="prompt:other"};
        var result=Decisions().Preview(request with{Selection=request.Selection with{Subject=subject}});
        Assert.Equal(QueryState.InvalidRequest,result.State);Assert.Equal("decision-subject-mismatch",result.Code);SameDecisionFiles(before,run.Directory);
    }

    [Theory] [InlineData("time")] [InlineData("source")]
    public void Decisions_ModifiedPreviewSelection_CannotReuseTheImmutableHostScope(string axis)
    {
        var run=Write("scope");var request=DecisionRequest(run,"scope");var service=Decisions();var preview=service.Preview(request).Data!;var before=DecisionHashes(run.Directory);
        var changed=axis=="time"?preview.Selection with{At=AefTime.Parse("2026-11-25T13:00:00Z")}:preview.Selection with{SourceId=new string('a',64)};
        var result=service.Record(preview with{Selection=changed});Assert.Equal(QueryState.InvalidRequest,result.State);Assert.Null(result.Data);SameDecisionFiles(before,run.Directory);
    }

    [Fact]
    public void Decisions_ChangedIndexOrUnconfiguredRoot_RefusesRatherThanSelectingLatest()
    {
        var run=Write("index");var request=DecisionRequest(run,"index");var service=Decisions();var preview=service.Preview(request).Data!;var before=DecisionHashes(run.Directory);
        Assert.Equal(QueryState.NotFound,Decisions(roots:[]).Preview(request).State);
        _=Write("new-source");Assert.Equal(QueryState.StaleCursor,service.Record(preview).State);SameDecisionFiles(before,run.Directory);
    }

    [Fact]
    public void Decisions_SourceIndexChangesInsideTheJournalGuard_RefusesBeforeFirstAppend()
    {
        var run=Write("guard");var request=DecisionRequest(run,"guard");var reads=0;
        var service=Decisions(identity:new DecisionIdentityCallback(()=>{if(++reads==4)_=Write("during-guard");}));
        var preview=service.Preview(request).Data!;var before=DecisionHashes(run.Directory);
        var result=service.Record(preview);Assert.Equal(QueryState.StaleCursor,result.State);Assert.Null(result.Data);SameDecisionFiles(before,run.Directory);
    }

    [Fact]
    public void Decisions_IndexChangesAfterSuccessfulAppend_ReturnsCommittedReceiptWithRefreshRequired()
    {
        var run=Write("after");var request=DecisionRequest(run,"after");
        var service=Decisions(journal:new DecisionJournalAfter(new AefDecisionJournal(clock:new DecisionClock()),()=>Write("after-commit")));
        var preview=service.Preview(request).Data!;var result=service.Record(preview);
        Assert.Equal(QueryState.Available,result.State);Assert.False(result.Data!.SourceStillCurrent);Assert.Equal(1,result.Data.Receipt.Batch);
        Assert.Single(File.ReadAllLines(Path.Combine(run.Directory,"overlays","events.ndjson")));
    }

    [Fact]
    public void Decisions_UnknownRequirementAndChangedSnapshot_KeepTheOriginalSource()
    {
        var run=Write("requirement");var request=DecisionRequest(run,"requirement");var service=Decisions();var before=DecisionHashes(run.Directory);
        var missing=service.Preview(request with{Intent=request.Intent with{Kind=AefOverlayKind.Acknowledge,Target=new(){Requirement="REQ-missing"}}});
        Assert.Equal(QueryState.NotFound,missing.State);Assert.Equal("decision-requirement-not-found",missing.Code);SameDecisionFiles(before,run.Directory);
        var stale=service.Preview(request with{SnapshotDigest=new string('f',64)});Assert.Equal(QueryState.StaleCursor,stale.State);SameDecisionFiles(before,run.Directory);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public void Decisions_ConfiguredRequirement_BindsCatalogueAndSeparatesPredictedAndVerifiedAuthority(bool trusted)
    {
        var run=Write("catalogue");var request=DecisionRequest(run,"catalogue",AefOverlayKind.Waive);
        var catalogue=new RequirementCatalogueReader().Read(Encoding.UTF8.GetBytes("""
            {"schemaVersion":"1.0","requirements":[{"id":"team:quality","selector":{"lane":"main","metric":"score","path":"case/metrics/score"},"acceptance":{"kind":"threshold","operator":">=","value":0.8},"aggregation":{"kind":"all","missing":"not_measured"},"freshnessSeconds":86400,"allowEffectiveOverrides":false}]}
            """));
        using var key=EcdsaP256Signer.Generate();var policy=trusted?new TrustPolicy([new TrustedKey("local-reviewer",key.PublicKey,["requirements:waive:team:quality"])]):TrustPolicy.Empty;
        var journal=new AefDecisionJournal(policy,key,new DecisionClock());
        var service=new DecisionCommandService(new SqliteEvidenceSourceLookup(Options),new SuiteIdentityReader(),journal,[Root],catalogue);
        request=request with{Intent=request.Intent with{Target=new(){Requirement="team:quality"}}};var before=DecisionHashes(run.Directory);
        var preview=service.Preview(request).Data!;Assert.Equal(trusted,preview.Preview.ExpectedRequirementWaiverAuthorized);SameDecisionFiles(before,run.Directory);
        var otherCatalogue=new DecisionCommandService(new SqliteEvidenceSourceLookup(Options),new SuiteIdentityReader(),journal,[Root]);
        Assert.Equal(QueryState.InvalidRequest,otherCatalogue.Record(preview).State);SameDecisionFiles(before,run.Directory);
        var recorded=service.Record(preview);Assert.Equal(QueryState.Available,recorded.State);Assert.Equal(trusted,recorded.Data!.Receipt.RequirementWaiverAuthorized);
        var now=DecisionHashes(run.Directory);foreach(var f in before)Assert.Equal(f.Value,now[f.Key]);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public void Decisions_PartialSigningFailure_ReportsUncertainWriteWithoutAReplacementReceipt(bool timeout)
    {
        var run=Write("failure");var request=DecisionRequest(run,"failure");using var key=EcdsaP256Signer.Generate();
        var service=Decisions(journal:new AefDecisionJournal(signer:new DecisionFailingSigner(key,timeout),clock:new DecisionClock()));
        var preview=service.Preview(request).Data!;var result=service.Record(preview);
        Assert.Equal(QueryState.Unavailable,result.State);Assert.Equal("decision-write-incomplete",result.Code);Assert.Null(result.Data);
        Assert.Single(File.ReadAllLines(Path.Combine(run.Directory,"overlays","events.ndjson")));
        Assert.False(File.Exists(Path.Combine(run.Directory,"overlays","seal-0001.json")));
        var failed=DecisionHashes(run.Directory);Assert.Null(service.Record(preview).Data);SameDecisionFiles(failed,run.Directory);
    }

    private sealed class DecisionIdentityCallback(Action after) : ISuiteIdentityReader
    {
        public SuiteIdentity Read(string directory,string? expectedRunHash=null)
        {var value=new SuiteIdentityReader().Read(directory,expectedRunHash);after();return value;}
    }
    private sealed class DecisionJournalAfter(IAefDecisionJournal inner,Action after) : IAefDecisionJournal
    {
        public AefDecisionPreview Preview(string directory,AefDecisionIntent intent,AefDecisionExpected? expected=null,string? scope=null,CancellationToken cancellationToken=default)=>inner.Preview(directory,intent,expected,scope,cancellationToken);
        public AefDecisionReceipt Record(string directory,AefDecisionPreview preview,Action<CancellationToken>? recheckAuthority=null,CancellationToken cancellationToken=default)
        {var receipt=inner.Record(directory,preview,recheckAuthority,cancellationToken);after();return receipt;}
    }
    private sealed class DecisionFailingSigner(IAefSigner key,bool timeout) : IAefSigner
    {
        public PublicKeyInfo PublicKey=>key.PublicKey;
        public string KeyId=>key.KeyId;
        public byte[] Sign(ReadOnlySpan<byte> message)
        {if(timeout)throw new TimeoutException("Test signing timeout;retain forensic journal");throw new CryptographicException("Test signing failure; retain forensic journal");}
    }
}

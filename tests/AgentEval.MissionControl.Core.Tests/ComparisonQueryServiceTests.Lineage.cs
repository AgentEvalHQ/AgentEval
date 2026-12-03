// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Integrity;
using AgentEval.Results.Signatures;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;
using AgentEval.Results.Adapters.Native;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    private static readonly AefTime ViewAt=AefTime.Parse("2026-11-25T12:00:00Z");
    private LineageQueryService Lineage(AefLineageLimits? limits=null,IAefLineageReader? reader=null,EvidenceIndexRoot[]? roots=null)=>
        new(new SqliteEvidenceSourceLookup(Options),reader??new AefLineageReader(),roots??[Root],limits:limits);
    private (string Id,string Directory) LineageFixture()
    {
        var source=Path.Combine(AppContext.BaseDirectory,"Fixtures","completed-eval");var target=Path.Combine(Root.Directory,"lineage-fixture");
        foreach(var file in Directory.GetFiles(source,"*",SearchOption.AllDirectories))
        {
            var destination=Path.Combine(target,Path.GetRelativePath(source,file));Directory.CreateDirectory(Path.GetDirectoryName(destination)!);File.Copy(file,destination);
        }
        return(_index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId,"lineage-fixture",target)).SourceId,target);
    }
    [Fact]
    public void Lineage_UnconfiguredInvalidCancelledAndUnboundInputs_PreserveTypedAbsence()
    {
        Assert.Equal(QueryState.NotConfigured,new LineageQueryService().Read(new("bad",default)).State);
        Assert.Throws<OperationCanceledException>(()=>new LineageQueryService().Read(new("bad",default),new(true)));
        Assert.Equal(QueryState.InvalidRequest,Lineage().Read(new("bad",ViewAt)).State);
        Assert.Equal(QueryState.NotFound,Lineage().Read(new(new string('a',64),ViewAt)).State);
        Assert.Throws<ArgumentOutOfRangeException>(()=>Lineage(new(){MaxDepth=257}));
        var run=Write("a");Assert.Equal(QueryState.NotFound,Lineage(roots:[]).Read(new(run.Id,ViewAt)).State);
    }
    [Fact]
    public void Lineage_RecordedRepeats_PreserveExactRollupLinksWithoutReplacingTheCaseWithATrial()
    {
        var run=Write("repeated",true,trials:3);var result=Lineage().Read(new(run.Id,ViewAt));
        Assert.Equal(QueryState.Available,result.State);var report=result.Data!;var graph=report.Graph;
        var root=Assert.Single(graph.ResultRoots);var rollup=graph.Results.Single(r=>r.ResultId==root.Id);
        Assert.Null(rollup.Trial);Assert.Equal(3,rollup.Trials!.N);Assert.Equal(3,rollup.Trials.Passed);Assert.True(rollup.Trials.Agree);
        var links=graph.Edges.Where(e=>e.From==root&&e.Kind=="rollup-trial").ToArray();Assert.Equal(3,links.Length);
        Assert.Equal(new long?[]{0,1,2},links.Select(e=>graph.Results.Single(r=>r.ResultId==e.To.Id).Trial).Order());
        Assert.Contains("no gate recorded",graph.RootMode);Assert.Equal("not-recorded",graph.TraceAvailability);Assert.Equal("not_checked",graph.SignatureTrust);
        Assert.Contains(graph.Metrics,m=>m.Id=="score"&&m.Minimum==0&&m.Maximum==100&&m.Direction=="higher_better");
        var json=QueryReportJson.Encode(report).ToJsonString();Assert.DoesNotContain(_temporary,json);Assert.DoesNotContain("secret definition body",json);
        Assert.Equal(report.Binding,Lineage().Read(new(run.Id,ViewAt,report.Binding)).Data!.Binding);
    }
    [Fact]
    public void Lineage_CompositeFixture_RetainsOnlyRecordedDecisiveEdgesAndOptionalChildMeaning()
    {
        var source=LineageFixture();var graph=Lineage().Read(new(source.Id,ViewAt)).Data!.Graph;
        var declared=graph.Results.Where(r=>r.Aggregation is not null).SelectMany(r=>r.Aggregation!.Value.GetProperty("decisive").EnumerateArray().Select(id=>(r.ResultId,id.GetString()))).ToArray();
        var edges=graph.Edges.Where(e=>e.Kind=="decisive-child").Select(e=>(e.From.Id,(string?)e.To.Id)).ToArray();
        Assert.Equal(declared,edges);Assert.NotEmpty(edges);
        Assert.Contains(graph.Results,r=>r.Component is { } c&&c.TryGetProperty("required",out var required)&&!required.GetBoolean());
        Assert.DoesNotContain(graph.Gates,g=>g.DecisionId==edges[0].Item1); // a composite rule never becomes a gate
        Assert.Equal("sealed-producer-declarations",graph.VerdictPathBasis);
    }
    [Theory]
    [InlineData("nodes")]
    [InlineData("edges")]
    [InlineData("depth")]
    [InlineData("capture")]
    [InlineData("response")]
    public void Lineage_Budgets_RefuseTheWholeGraph(string kind)
    {
        var run=Write("a",true,trials:3);
        var limits=kind switch{"nodes"=>new AefLineageLimits{MaxNodes=1},"edges"=>new(){MaxEdges=1},"depth"=>new(){MaxDepth=1},"capture"=>new(){MaxCaptureBytes=1},_=>new(){MaxResponseBytes=1}};
        var result=Lineage(limits).Read(new(run.Id,ViewAt));Assert.Equal(QueryState.ResourceLimit,result.State);Assert.Null(result.Data);
    }
    [Fact]
    public void Lineage_ResponseBudget_CountsTheActualRenderedEnumsAndPropertyNames()
    {
        var run=Write("a",true,trials:3);var report=Lineage().Read(new(run.Id,ViewAt)).Data!;
        var bytes=Encoding.UTF8.GetByteCount(QueryReportJson.Encode(report).ToJsonString());
        Assert.Equal(QueryState.Available,Lineage(new(){MaxResponseBytes=bytes}).Read(new(run.Id,ViewAt)).State);
        Assert.Equal(QueryState.ResourceLimit,Lineage(new(){MaxResponseBytes=bytes-1}).Read(new(run.Id,ViewAt)).State);
    }
    [Fact]
    public void Lineage_TamperWrongHashAndChangedIndex_RefuseWithoutPartialNodes()
    {
        var run=Write("a",true,trials:3);var saved=Lineage().Read(new(run.Id,ViewAt)).Data!.Binding;
        Assert.Equal(QueryState.StaleCursor,Lineage().Read(new(run.Id,ViewAt,saved with{RunHash=new string('e',64)})).State);
        Write("new-source");Assert.Equal(QueryState.StaleCursor,Lineage().Read(new(run.Id,ViewAt,saved)).State);
        File.AppendAllText(Path.Combine(run.Directory,"results.ndjson")," ");
        var tampered=Lineage().Read(new(run.Id,ViewAt));Assert.Equal(QueryState.Unavailable,tampered.State);Assert.Null(tampered.Data);
    }
    [Fact]
    public void Lineage_IndexChangesDuringRead_DiscardsAnEarlierSuccessfulGraph()
    {
        var run=Write("a",true,trials:3);var reader=new LineageCallback(new AefLineageReader(),()=>Write("concurrent"));
        var result=Lineage(reader:reader).Read(new(run.Id,ViewAt));Assert.Equal(QueryState.StaleCursor,result.State);Assert.Null(result.Data);
    }
    [Fact]
    public void Lineage_RecordedGate_DoesNotRecomputeItsDecisionFromTheDisplayedResultState()
    {
        var run=Write("gated",gate:new(){GateId="ci:regression",Rule="NoNewFailures",Outcome=AefGateOutcome.Ship,ExitCode=0});
        var graph=Lineage().Read(new(run.Id,ViewAt)).Data!.Graph;
        var gate=Assert.Single(graph.Gates);Assert.Equal("ship",gate.Outcome);Assert.Equal("failed",Assert.Single(graph.Results).SealedState);
        Assert.Equal("recorded-gates",graph.RootMode);Assert.Equal(gate.DecisionId,Assert.Single(graph.GateRoots).Id);
        Assert.Contains(graph.Edges,e=>e.From.Id==gate.DecisionId&&e.Kind=="gate-input");Assert.Empty(gate.Decisive);
    }
    [Fact]
    public void Lineage_OverlayHistory_KeepsSealedCausalityAndVerifiedEffectiveStatesSeparate()
    {
        var source=LineageFixture();var original=Lineage().Read(new(source.Id,ViewAt)).Data!.Graph;
        var target=original.Results.First(r=>r.SealedState=="failed").ResultId;var overlay=AefOverlayWriter.Open(source.Directory);
        var overridden=overlay.Append(new(){Kind=AefOverlayKind.Override,Target=new(){Result=target},By=new("reviewer:unit",AefAssurance.Authenticated),At=ViewAt,State=AefState.Warn,Reason="unit review"});
        var acknowledged=overlay.Append(new(){Kind=AefOverlayKind.Acknowledge,Target=AefOverlayTarget.TheRun,By=new("reviewer:unit",AefAssurance.SelfAttested),At=ViewAt});
        var waived=overlay.Append(new(){Kind=AefOverlayKind.Waive,Target=new(){Result=target},By=new("reviewer:unit",AefAssurance.SelfAttested),At=ViewAt,Expires=AefTime.Parse("2026-11-26T00:00:00Z"),Reason="temporary unit waiver"});
        overlay.SealBatch();
        overlay.Append(new(){Kind=AefOverlayKind.Override,Target=new(){Result=target},By=new("reviewer:unit",AefAssurance.SelfAttested),At=ViewAt,State=AefState.Passed,Reason="unsealed tail"});
        var graph=Lineage().Read(new(source.Id,ViewAt)).Data!.Graph;var changed=graph.Results.Single(r=>r.ResultId==target);
        Assert.Equal("failed",changed.SealedState);Assert.Equal("warn",changed.EffectiveState);Assert.Equal(overridden,changed.OverrideEvent);
        Assert.Equal(original.Edges,graph.Edges);Assert.Equal(original.RunHash,graph.RunHash);Assert.NotEqual(original.SnapshotDigest,graph.SnapshotDigest);
        Assert.Equal(1,graph.UnsealedEvents);Assert.Equal(original.Decisions.Count+4,graph.Decisions.Count);
        Assert.Equal(original.Decisions.Select(e=>e.EventId),graph.Decisions.Take(original.Decisions.Count).Select(e=>e.EventId));
        Assert.Equal("self-attested",graph.Decisions.Single(e=>e.EventId==overridden).Assurance);
        Assert.Null(graph.Decisions.Single(e=>e.EventId==acknowledged).Current);
        Assert.True(graph.Decisions.Single(e=>e.EventId==waived).WaiverActive);
        Assert.False(graph.Decisions.Last().Verified);Assert.False(graph.Decisions.Last().Current);
        Assert.Equal(graph.Decisions.Select(e=>e.Line).Order(),graph.Decisions.Select(e=>e.Line));
    }
    [Theory]
    [InlineData("cycle")]
    [InlineData("duplicate")]
    [InlineData("missing-parent")]
    public void Lineage_MalformedReferencesOrCycles_RefuseWithoutWalkingUnboundedParents(string fault)
    {
        var run=Write("bad");var file=Path.Combine(run.Directory,"results.ndjson");var root=JsonNode.Parse(File.ReadAllLines(file)[0])!.AsObject();
        if(fault=="duplicate")File.AppendAllText(file,root.ToJsonString()+"\n");
        else{root["parentResultId"]=fault=="cycle"?root["resultId"]!.DeepClone():JsonValue.Create("r_"+new string('e',31));File.WriteAllText(file,root.ToJsonString()+"\n");}
        var result=Lineage().Read(new(run.Id,ViewAt));Assert.Equal(QueryState.Unavailable,result.State);Assert.Null(result.Data);
    }
    [Fact]
    public void Lineage_UnknownExtensionShape_DoesNotTurnAValidResultIntoAnUncheckedJsonRead()
    {
        var run=Write("future");var file=Path.Combine(run.Directory,"results.ndjson");var rows=File.ReadAllLines(file).Select(l=>JsonNode.Parse(l)!.AsObject()).ToArray();
        foreach(var row in rows)row["ext"]!["agenteval.comparison"]="unknown future producer profile";
        File.WriteAllText(file,string.Join("\n",rows.Select(r=>r.ToJsonString()))+"\n");File.Delete(Path.Combine(run.Directory,"seal.json"));AefSealer.Seal(run.Directory);
        _index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId,Path.GetRelativePath(Root.Directory,run.Directory).Replace('\\','/'),run.Directory));
        var graph=Lineage().Read(new(run.Id,ViewAt)).Data!.Graph;Assert.All(graph.Results,r=>Assert.Null(r.ComparisonFacts));
    }
    [Fact]
    public void Lineage_DisagreeingTrials_RetainsTheRecordedPassRuleAndFlakyFact()
    {
        var run=Write("flaky",true,trials:3,failTrial:1);var graph=Lineage().Read(new(run.Id,ViewAt)).Data!.Graph;
        var root=graph.Results.Single(r=>r.Trials is not null);
        Assert.Equal("passed",root.SealedState);Assert.Equal(2,root.Trials!.Passed);Assert.False(root.Trials.Agree);
        Assert.Equal("AtLeast",root.Trials.Aggregation);Assert.Equal(1,graph.ExecutionPolicy!.Value.GetProperty("requirePasses").GetInt32());
        var linked=graph.Edges.Where(e=>e.From.Id==root.ResultId&&e.Kind=="rollup-trial").Select(e=>graph.Results.Single(r=>r.ResultId==e.To.Id)).ToArray();
        Assert.Equal(3,linked.Length);Assert.Single(linked,r=>r.SealedState=="failed"&&r.Trial==1);
        Assert.All(linked,r=>{Assert.Equal(root.CaseId,r.CaseId);Assert.Equal(root.Path,r.Path);});
    }
    [Theory]
    [InlineData("aggregation")]
    [InlineData("gate-inputs")]
    public void Lineage_MalformedNestedMetadata_ReturnsTypedRefusalBeforeGraphTraversal(string fault)
    {
        var run=Write("shape",gate:new(){GateId="gate:unit",Rule="AllPass",Outcome=AefGateOutcome.NoShip,ExitCode=1});
        var file=Path.Combine(run.Directory,fault=="aggregation"?"results.ndjson":"gates.ndjson");
        var rows=File.ReadAllLines(file).Select(l=>JsonNode.Parse(l)!.AsObject()).ToArray();
        rows[0][fault=="aggregation"?"aggregation":"inputs"]="malformed metadata";
        File.WriteAllText(file,string.Join("\n",rows.Select(r=>r.ToJsonString()))+"\n");
        var result=Lineage().Read(new(run.Id,ViewAt));Assert.Equal(QueryState.Unavailable,result.State);Assert.Null(result.Data);
    }
    private sealed class LineageCallback(IAefLineageReader inner,Action callback):IAefLineageReader
    {
        public VerifiedAefLineage Read(string directory,string hash,AefTime at,AefLineageLimits limits,TrustPolicy? policy=null,CancellationToken cancellationToken=default)
        {var result=inner.Read(directory,hash,at,limits,policy,cancellationToken);callback();return result;}
    }
}

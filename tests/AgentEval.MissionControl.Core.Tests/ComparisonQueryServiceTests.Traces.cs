// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Integrity;
using AgentEval.Results.Observations;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.MissionControl.Core.Tests;

// Explicitly synthetic protocol/writer and SQLite integration; no provider calls.
public sealed partial class ComparisonQueryServiceTests
{
    private const string TraceId="4bf92f3577b34da6a3ce929d0e0e4736"; // DevSkim: ignore DS173237 — W3C Trace Context example id
    private const string RootSpan="0000000000000001",ChildSpan="0000000000000002",OtherSpan="0000000000000003";
    private TraceQueryService Traces(AefTraceLimits? limits=null,IAefTraceReader? reader=null,EvidenceIndexRoot[]? roots=null,TrustPolicy? policy=null)=>
        new(new SqliteEvidenceSourceLookup(Options),reader??new AefTraceReader(),roots??[Root],policy,limits);
    private static JsonObject[] TraceMessages()=>
    [
        JsonNode.Parse("""
        {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"synthetic-agent"}}]},"scopeSpans":[{"scope":{"name":"synthetic-trace-test","version":"1"},"spans":[
        {"traceId":"TRACE_CONTEXT_ID","spanId":"0000000000000001","name":"invoke_agent synthetic","kind":3,"startTimeUnixNano":"1","endTimeUnixNano":"10","attributes":[{"key":"gen_ai.operation.name","value":{"stringValue":"invoke_agent"}},{"key":"gen_ai.usage.input_tokens","value":{"intValue":"9007199254740993"}}]},
        {"traceId":"TRACE_CONTEXT_ID","spanId":"0000000000000002","parentSpanId":"0000000000000001","name":"tool call synthetic","startTimeUnixNano":"9007199254740993","endTimeUnixNano":"18446744073709551615","status":{"code":2,"message":"synthetic telemetry error; no evaluation verdict"},"attributes":[{"key":"gen_ai.usage.output_tokens","value":{"intValue":"12"}},{"key":"gen_ai.usage.completion_tokens","value":{"intValue":"13"}}],"events":[{"name":"recorded event","timeUnixNano":"18446744073709551615"}],"links":[{"traceId":"TRACE_CONTEXT_ID","spanId":"0000000000000001"}]}]}]}]}
        """.Replace("TRACE_CONTEXT_ID", TraceId, StringComparison.Ordinal))!.AsObject(),
        JsonNode.Parse("""
        {"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"TRACE_CONTEXT_ID","spanId":"0000000000000003","parentSpanId":"ffffffffffffffff","name":"external parent boundary","startTimeUnixNano":"0","endTimeUnixNano":"0"}]}]}]}
        """.Replace("TRACE_CONTEXT_ID", TraceId, StringComparison.Ordinal))!.AsObject()
    ];
    private (string Id,string Directory,string ResultId) WriteTrace(string name,JsonObject[]? messages=null,bool capture=true,bool recording=true,bool link=true)
    {
        var directory=Path.Combine(Root.Directory,name);var writer=AefRunWriter.Create(directory,new(){RunId="trace-"+name,
            Producer=new(){Name="synthetic-trace-regression",Version="1"},Subject=new(){Ref="agent:synthetic",Kind=AefSubjectKind.Agent,Version="1"},
            StartedAt=Start,ContentCapture=capture?AefContentCapture.On:AefContentCapture.Off,Execution=new(){TargetMode=AefTargetMode.Mocked}});
        writer.SetMetrics([new(){Id="q",Kind=AefMetricKind.Score,Direction=AefMetricDirection.HigherBetter,Scale=AefScale.Between(0,1)}]);
        if(recording)foreach(var message in messages??TraceMessages())writer.AddTraces(message);
        var reason=capture?writer.PutBlob("Private synthetic blob never returned by the recording query."u8):null;
        var result=writer.AddResult(new(){CaseId="one",Path="quality",Evaluator=new("code:trace-test"),State=AefState.Passed,
            Scores=[new(){Metric="q",Value=.9}],TraceLink=link?new(TraceId,ChildSpan):null,Reasoning=reason});
        writer.AddResult(new(){CaseId="two",Path="quality",Evaluator=new("code:trace-test"),State=AefState.Passed,Scores=[new(){Metric="q",Value=.9}]});
        writer.SetSummary(new(){Lanes=[new("quality",[new(){Metric="q",Path="quality"}])]});writer.Close(AefRunStatus.Completed,Start.AddSeconds(1));AefSealer.Seal(directory);
        var id=_index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId,name,directory)).SourceId;return(id,directory,result.ResultId);
    }
    [Fact]
    public void Trace_ExistingConformanceRecording_UsesExactLinksAndDetachedVerifiedIdentity()
    {
        var source=LineageFixture();var report=Traces().Read(new(source.Id,ViewAt)).Data!;var trace=report.Recording;
        Assert.Equal("recorded",trace.Availability);Assert.Equal(2,trace.Spans.Count);Assert.Single(trace.Contexts);Assert.Single(trace.Roots);
        Assert.Equal("intact",trace.Integrity);Assert.Equal("not_checked",trace.SignatureTrust);Assert.Equal("sealed-recording",trace.Basis);
        Assert.Contains(trace.Spans,s=>s.Field("model.request").TextValue=="gpt-5.1");
        var link=trace.RecordedLinks.First(l=>l.Kind=="result"&&l.SpanId is not null);
        var exact=Traces().Read(new(source.Id,ViewAt,link.Id,report.Binding)).Data!;
        Assert.Equal(link,exact.Recording.SelectedLink);Assert.Equal("linked-span",exact.Recording.SelectionAvailability);
        Assert.Contains(exact.Recording.Spans,s=>s.Reference==new AefTraceSpanReference(link.TraceId,link.SpanId!));
        var json=QueryReportJson.Encode(exact).ToJsonString();Assert.DoesNotContain(_temporary,json);Assert.DoesNotContain("blobs/sha256",json);
        Assert.Equal(QueryReportJson.Digest(exact),QueryReportJson.Digest(Traces().Read(new(source.Id,ViewAt,link.Id,report.Binding)).Data!));
    }
    [Fact]
    public void Trace_MultipleMessages_PreserveExactTimesConflictsEventsAndExternalParentageWithoutInferringVerdicts()
    {
        var run=WriteTrace("multi");var recording=Traces().Read(new(run.Id,ViewAt,run.ResultId)).Data!.Recording;
        Assert.Equal(2,recording.MessageCount);Assert.Equal(3,recording.Spans.Count);Assert.Equal(2,recording.Contexts.Count);Assert.Equal(2,recording.Roots.Count);
        var root=recording.Spans.Single(s=>s.Reference.SpanId==RootSpan);Assert.Equal("9007199254740993",root.Field("tokens.input").IntegerValue);
        var child=recording.Spans.Single(s=>s.Reference.SpanId==ChildSpan);Assert.Equal("local",child.ParentAvailability);Assert.Equal("18446744073709551615",child.EndNanos);
        Assert.Equal((ulong.MaxValue-9007199254740993UL).ToString(CultureInfo.InvariantCulture),child.DurationNanos);
        var conflicting=child.Field("tokens.output");Assert.Equal(OtlpFieldState.Conflict,conflicting.State);Assert.Null(conflicting.IntegerValue);
        Assert.Equal(new[]{"12","13"},conflicting.Sources.Select(s=>s.IntegerValue).Order());Assert.Equal("18446744073709551615",Assert.Single(child.Events).TimeNanos);
        Assert.Equal(2,child.StatusCode);Assert.Equal(OtlpFieldState.Missing,child.Field("cost").State);
        Assert.Contains(recording.Edges,e=>e.Kind=="span-link"&&e.Availability=="local"&&e.From==child.Reference&&e.To==root.Reference);
        var external=recording.Spans.Single(s=>s.Reference.SpanId==OtherSpan);Assert.Equal("external",external.ParentAvailability);
        Assert.Equal("0",external.StartNanos);Assert.Equal("0",external.DurationNanos);Assert.Equal("recorded",external.Timing);
        var context=recording.Contexts.Single(c=>c.Id==external.ContextId);Assert.Equal(2,recording.Resources.Single(r=>r.Id==context.ResourceId).MessageLine);
        Assert.Contains(recording.Edges,e=>e.Kind=="parent-child"&&e.Availability=="external");
        Assert.Equal("on",recording.ContentCapture);Assert.Equal("mocked",recording.TargetMode);Assert.DoesNotContain("Private synthetic blob",QueryReportJson.Encode(recording).ToJsonString());
    }
    [Fact]
    public void Trace_AbsentEmptyExternalAndUnlinkedRecordings_RemainDistinct()
    {
        var absent=WriteTrace("absent",recording:false,link:false);var none=Traces().Read(new(absent.Id,ViewAt,absent.ResultId)).Data!.Recording;
        Assert.Equal("not-recorded",none.Availability);Assert.Equal("not-recorded",none.SelectionAvailability);Assert.Empty(none.Spans);
        var external=WriteTrace("external",recording:false);var referenced=Traces().Read(new(external.Id,ViewAt,external.ResultId)).Data!.Recording;
        Assert.Equal("not-recorded",referenced.Availability);Assert.Equal("external-recording-not-captured",referenced.SelectionAvailability);Assert.NotNull(referenced.SelectedLink);
        var empty=WriteTrace("empty",messages:[new(){["resourceSpans"]=new JsonArray()}],link:false);
        Assert.Equal("recorded-empty",Traces().Read(new(empty.Id,ViewAt)).Data!.Recording.Availability);
        var unlinked=WriteTrace("unlinked",link:false);Assert.Equal("not-recorded",Traces().Read(new(unlinked.Id,ViewAt,unlinked.ResultId)).Data!.Recording.SelectionAvailability);
        Assert.Equal(QueryState.NotFound,Traces().Read(new(unlinked.Id,ViewAt,"r_missing")).State);
    }
    [Theory]
    [InlineData("capture")][InlineData("trace-bytes")][InlineData("messages")][InlineData("spans")]
    [InlineData("edges")][InlineData("depth")][InlineData("items")][InlineData("declarations")][InlineData("response")]
    public void Trace_Budgets_RefuseWholeRecordingsWithoutPartialSpans(string kind)
    {
        var run=WriteTrace("bounded");var limits=kind switch
        {
            "capture"=>new AefTraceLimits{MaxCaptureBytes=1},"trace-bytes"=>new(){MaxTraceBytes=1},"messages"=>new(){MaxMessages=1},
            "spans"=>new(){MaxSpans=2},"edges"=>new(){MaxEdges=1},"depth"=>new(){MaxDepth=1},"items"=>new(){MaxItems=1},
            "declarations"=>new(){MaxDeclarations=1},_=>new(){MaxResponseBytes=1}
        };
        var result=Traces(limits).Read(new(run.Id,ViewAt));Assert.Equal(QueryState.ResourceLimit,result.State);Assert.Null(result.Data);
    }
    [Fact]
    public void Trace_ResponseBudget_UsesActualRawJsonEnumsEscapingAndPropertyNames()
    {
        var run=WriteTrace("response");var report=Traces().Read(new(run.Id,ViewAt)).Data!;var size=Encoding.UTF8.GetByteCount(QueryReportJson.Encode(report).ToJsonString());
        Assert.Equal(QueryState.Available,Traces(new(){MaxResponseBytes=size}).Read(new(run.Id,ViewAt)).State);
        Assert.Equal(QueryState.ResourceLimit,Traces(new(){MaxResponseBytes=size-1}).Read(new(run.Id,ViewAt)).State);
    }
    [Fact]
    public void Trace_ItemBudget_IsSharedAcrossMessagesIncludingUnknownFields()
    {
        var messages=TraceMessages();foreach(var message in messages)message["budgetProbe"]=new JsonArray(Enumerable.Range(0,200).Select(i=>(JsonNode?)JsonValue.Create(i)).ToArray());
        var single=WriteTrace("one-message",messages:[(JsonObject)messages[0].DeepClone()]);
        Assert.Equal(QueryState.Available,Traces(new(){MaxItems=450}).Read(new(single.Id,ViewAt)).State);
        var multiple=WriteTrace("two-messages",messages);var answer=Traces(new(){MaxItems=450}).Read(new(multiple.Id,ViewAt));
        Assert.Equal(QueryState.ResourceLimit,answer.State);Assert.Null(answer.Data);
    }
    [Fact]
    public void Trace_SharedResourceAcrossManyScopes_IsNotRepeatedIntoTheResponse()
    {
        var message=TraceMessages()[0];var resource=message["resourceSpans"]![0]!;
        resource["resource"]!["attributes"]!.AsArray().Add(new JsonObject{["key"]="synthetic.shared-metadata",["value"]=new JsonObject{["stringValue"]=new string('x',12000)}});
        var scopes=resource["scopeSpans"]!.AsArray();scopes.Clear();
        for(var i=1;i<=256;i++)scopes.Add(new JsonObject{["scope"]=new JsonObject{["name"]="synthetic-scope-"+i},["spans"]=new JsonArray(new JsonObject{
            ["traceId"]=TraceId,["spanId"]=i.ToString("x16",CultureInfo.InvariantCulture),["name"]="synthetic-recorded-span"})});
        var run=WriteTrace("shared-context",[message]);var answer=Traces().Read(new(run.Id,ViewAt));
        Assert.Equal(QueryState.Available,answer.State);Assert.Equal(256,answer.Data!.Recording.Contexts.Count);Assert.Equal(256,answer.Data.Recording.Spans.Count);
        var shared=Assert.Single(answer.Data.Recording.Resources);Assert.All(answer.Data.Recording.Contexts,c=>Assert.Equal(shared.Id,c.ResourceId));
        Assert.True(Encoding.UTF8.GetByteCount(QueryReportJson.Encode(answer.Data).ToJsonString())<2<<20);
    }
    [Theory]
    [InlineData("duplicate")][InlineData("cycle")][InlineData("number")][InlineData("enum")][InlineData("oversized-value")]
    public void Trace_ProtocolValidButUnsafeOrMalformedOtlp_RefusesWithoutPartialRecording(string fault)
    {
        var messages=TraceMessages();var spans=messages[0]["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray();
        if(fault=="duplicate")spans.Add(spans[1]!.DeepClone());
        if(fault=="cycle")spans[0]!["parentSpanId"]=ChildSpan;
        if(fault=="number")spans[1]!["endTimeUnixNano"]="-1";
        if(fault=="enum")spans[1]!["kind"]="SPAN_KIND_CLIENT";
        if(fault=="oversized-value")spans[1]!["name"]=new string('x',16385);
        var run=WriteTrace("malformed",messages);Assert.Equal(AefOutcome.Intact,AefRunVerifier.Verify(AefRunFolder.Open(run.Directory)).Outcome);
        var answer=Traces().Read(new(run.Id,ViewAt,run.ResultId));
        if(fault=="oversized-value")Assert.Equal(QueryState.ResourceLimit,answer.State);else Assert.Equal(QueryState.Unavailable,answer.State);
        Assert.Null(answer.Data);
    }
    [Fact]
    public void Trace_AbsentAndInvalidTiming_AreNotConvertedIntoZeroDurationSuccess()
    {
        var messages=TraceMessages();var spans=messages[0]["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!;
        spans[0]!.AsObject().Remove("startTimeUnixNano");spans[1]!["endTimeUnixNano"]="1";
        var run=WriteTrace("time",messages);var recording=Traces().Read(new(run.Id,ViewAt)).Data!.Recording;
        Assert.Null(recording.Spans[0].StartNanos);Assert.Equal("not-recorded",recording.Spans[0].Timing);Assert.Null(recording.Spans[0].DurationNanos);
        Assert.Equal("invalid-range",recording.Spans[1].Timing);Assert.Null(recording.Spans[1].DurationNanos);
    }
    [Fact]
    public void Trace_InvalidNormalizedCount_KeepsIssueAndRawEvidenceWithoutSupplyingAUsableCount()
    {
        var messages=TraceMessages();messages[0]["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!["attributes"]![1]!["value"]!["intValue"]="-1";
        var run=WriteTrace("invalid-field",messages);var span=Traces().Read(new(run.Id,ViewAt)).Data!.Recording.Spans[0];var field=span.Field("tokens.input");
        Assert.Equal(OtlpFieldState.Invalid,field.State);Assert.Null(field.IntegerValue);var origin=Assert.Single(field.Sources);
        Assert.Equal("negative-count",origin.Issue);Assert.Null(origin.IntegerValue);Assert.Contains("-1",span.RawSpan.GetRawText());
    }
    [Fact]
    public void Trace_ExplicitOffCapture_KeepsPermittedRecordedStructureWithoutClaimingContentCertification()
    {
        var run=WriteTrace("off",capture:false);var report=Traces().Read(new(run.Id,ViewAt)).Data!;
        Assert.Equal("off",report.Recording.ContentCapture);Assert.Equal("invoke_agent synthetic",report.Recording.Spans[0].Name);
        Assert.Equal(OtlpFieldState.Present,report.Recording.Spans[0].Field("operation").State);
        Assert.DoesNotContain("gen_ai.input.messages",QueryReportJson.Encode(report).ToJsonString());
    }
    [Fact]
    public void Trace_AuthorizedWithheldBlob_ReportsIntactWithheldWithoutReturningBlobContent()
    {
        var run=WriteTrace("withheld");var first=JsonNode.Parse(File.ReadAllText(Path.Combine(run.Directory,"results.ndjson")).Split('\n',StringSplitOptions.RemoveEmptyEntries)[0])!;
        var hash=((string)first["reasoning"]!["blob"]!)[7..];using var signer=EcdsaP256Signer.Generate();var overlay=AefOverlayWriter.Open(run.Directory);
        overlay.Append(new(){Kind=AefOverlayKind.Redact,Target=new(){Blob=hash},By=new("reviewer:trace",AefAssurance.Signed),At=ViewAt,Reason="synthetic privacy regression"});overlay.SealBatch(signer);
        File.Delete(Path.Combine(run.Directory,"blobs","sha256",hash[..2],hash));
        Assert.Equal(QueryState.Unavailable,Traces().Read(new(run.Id,ViewAt)).State);
        var policy=new TrustPolicy([new TrustedKey("reviewer:trace",signer.PublicKey,[TrustPolicy.Redact])]);var report=Traces(policy:policy).Read(new(run.Id,ViewAt)).Data!;
        Assert.Equal(1,report.Recording.WithheldBlobs);Assert.Equal("intact",report.Recording.Integrity);Assert.DoesNotContain("Private synthetic blob",QueryReportJson.Encode(report).ToJsonString());
    }
    [Fact]
    public void Trace_StaleBindingTamperChangedIndexAndCancellation_NeverRetainAnEarlierSuccess()
    {
        var run=WriteTrace("exact");var first=Traces().Read(new(run.Id,ViewAt)).Data!;
        Assert.Equal(QueryState.StaleCursor,Traces().Read(new(run.Id,ViewAt,Expected:first.Binding with{RunHash=new string('e',64)})).State);
        Write("new-index-source");Assert.Equal(QueryState.StaleCursor,Traces().Read(new(run.Id,ViewAt,Expected:first.Binding)).State);
        File.AppendAllText(Path.Combine(run.Directory,"traces.otlp.jsonl")," ");var tamper=Traces().Read(new(run.Id,ViewAt));Assert.Equal(QueryState.Unavailable,tamper.State);Assert.Null(tamper.Data);
        Assert.Throws<OperationCanceledException>(()=>Traces().Read(new(run.Id,ViewAt),new(true)));
    }
    [Fact]
    public void Trace_SourceChangesDuringRead_DiscardEarlierRecording()
    {
        var run=WriteTrace("concurrent");var reader=new TraceCallback(new AefTraceReader(),()=>Write("concurrent-index-update"));
        var answer=Traces(reader:reader).Read(new(run.Id,ViewAt));Assert.Equal(QueryState.StaleCursor,answer.State);Assert.Null(answer.Data);
    }
    [Fact]
    public void Trace_UnconfiguredInvalidAndUnboundInputs_PreserveTypedAbsence()
    {
        Assert.Equal(QueryState.NotConfigured,new TraceQueryService().Read(new("bad",default)).State);
        Assert.Throws<OperationCanceledException>(()=>new TraceQueryService().Read(new("bad",default),new(true)));
        Assert.Equal(QueryState.InvalidRequest,Traces().Read(new("bad",ViewAt)).State);
        Assert.Equal(QueryState.NotFound,Traces().Read(new(new string('a',64),ViewAt)).State);
        Assert.Throws<ArgumentOutOfRangeException>(()=>Traces(new(){MaxSpans=10001}));
        var run=WriteTrace("authority");Assert.Equal(QueryState.NotFound,Traces(roots:[]).Read(new(run.Id,ViewAt)).State);
        Assert.Equal(QueryState.InvalidRequest,Traces().Read(new(run.Id,ViewAt," ")).State);
    }
    private sealed class TraceCallback(IAefTraceReader inner,Action callback):IAefTraceReader
    {
        public VerifiedAefTrace Read(string directory,string hash,AefTime at,AefTraceLimits limits,string? resultId=null,TrustPolicy? policy=null,CancellationToken cancellationToken=default)
        {var recording=inner.Read(directory,hash,at,limits,resultId,policy,cancellationToken);callback();return recording;}
    }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using AgentEval.Cli;
using AgentEval.Indexing;
using AgentEval.MissionControl.Core;
using AgentEval.Results;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.Tests.Cli;

public sealed partial class EvidenceCommandTests
{
    private (string Id,string ResultId,string Directory) WriteRecordedTraceRun()
    {
        const string traceId = "4bf92f3577b34da6a3ce929d0e0e4736"; // DevSkim: ignore DS173237 — W3C Trace Context example id
        var run=WriteRun("recorded-trace");
        File.WriteAllText(Path.Combine(run.Directory,"traces.otlp.jsonl"),"""
        {"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"TRACE_CONTEXT_ID","spanId":"00f067aa0ba902b7","name":"SYNTHETIC query regression","startTimeUnixNano":"9007199254740993","endTimeUnixNano":"18446744073709551615","status":{"code":2},"attributes":[{"key":"gen_ai.operation.name","value":{"stringValue":"invoke_agent"}}]}]}]}]}
        """.Replace("TRACE_CONTEXT_ID", traceId, StringComparison.Ordinal)+"\n");
        var file=Path.Combine(run.Directory,"results.ndjson");var result=JsonNode.Parse(File.ReadAllText(file))!;
        result["traceLink"]=new JsonObject{["traceId"]=traceId,["spanId"]="00f067aa0ba902b7"};File.WriteAllText(file,result.ToJsonString()+"\n");
        var header=Path.Combine(run.Directory,"run.json");var metadata=JsonNode.Parse(File.ReadAllText(header))!;
        metadata["execution"]!["targetMode"]="mocked";File.WriteAllText(header,metadata.ToJsonString());
        File.Delete(Path.Combine(run.Directory,"seal.json"));AefSealer.Seal(run.Directory);
        using var writer=new SqliteEvidenceIndexWriter(new(){DatabasePath=Database},new SqliteEvidenceIndexSchema());
        writer.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId,"recorded-trace",run.Directory));return run;
    }
    [Fact]
    public void Query_SealedTrace_MatchesCoreAndExactSelectionWithoutPromotingTelemetryToAnEvaluationVerdict()
    {
        var run=WriteRecordedTraceRun();var service=new TraceQueryService(new SqliteEvidenceSourceLookup(new(){DatabasePath=Database}),new AefTraceReader(),[Root]);
        var expected=service.Read(new(run.Id,AefTime.Parse(At),run.ResultId)).Data!;
        var request=Request("trace",run.Id) with{At=At,ResultId=run.ResultId,ExpectedInstance=expected.Binding.IndexInstanceId,
            ExpectedGeneration=expected.Binding.IndexGeneration,ExpectedRun=expected.Binding.RunHash,ExpectedData=QueryReportJson.Digest(expected)};
        var actual=Run(request);Assert.Equal(ExitCodes.Success,actual.Exit);Assert.True(JsonNode.DeepEquals(QueryReportJson.Encode(expected),actual.Json["data"]));
        Assert.Equal("linked-span",(string?)actual.Json["data"]!["recording"]!["selectionAvailability"]);
        Assert.Equal("18446744073709551615",(string?)actual.Json["data"]!["recording"]!["spans"]![0]!["endNanos"]);
        Assert.Equal("staleCursor",(string?)Run(request with{ExpectedRun=new string('e',64)}).Json["state"]);
        var changed=Run(request with{ExpectedData=new string('e',64)});Assert.Equal("query-data-changed",(string?)changed.Json["code"]);Assert.Null(changed.Json["data"]);
        Assert.DoesNotContain(run.Directory,actual.Json.ToJsonString());
    }
    [Fact]
    public void Query_SealedTrace_AbsentCaptureIsAvailableButTamperedOrMissingSelectedResultReturnsNoData()
    {
        var absent=WriteRun("no-trace");var none=Run(Request("trace",absent.Id) with{At=At,ResultId=absent.ResultId});
        Assert.Equal(ExitCodes.Success,none.Exit);Assert.Equal("not-recorded",(string?)none.Json["data"]!["recording"]!["availability"]);
        var run=WriteRecordedTraceRun();var missing=Run(Request("trace",run.Id) with{At=At,ResultId="r_missing"});
        Assert.Equal(ExitCodes.RuntimeError,missing.Exit);Assert.Equal("notFound",(string?)missing.Json["state"]);Assert.Null(missing.Json["data"]);
        File.AppendAllText(Path.Combine(run.Directory,"traces.otlp.jsonl")," ");var tampered=Run(Request("trace",run.Id) with{At=At,ResultId=run.ResultId});
        Assert.Equal(ExitCodes.RuntimeError,tampered.Exit);Assert.Null(tampered.Json["data"]);
    }
    [Theory]
    [InlineData("no-time")][InlineData("two-sources")][InlineData("strict")][InlineData("run-without-revision")]
    [InlineData("cursor")][InlineData("page")][InlineData("version")]
    public void Query_SealedTraceInvalidSelectors_RefuseWithoutBroaderFallback(string kind)
    {
        var run=WriteRecordedTraceRun();var request=Request("trace",run.Id) with{At=At};request=kind switch
        {
            "no-time"=>request with{At=null},"two-sources"=>request with{SourceIds=[run.Id,run.Id]},"strict"=>request with{Strict=true},
            "run-without-revision"=>request with{ExpectedRun=new string('e',64)},"cursor"=>request with{Cursor="ignored?"},
            "page"=>request with{PageSize=1},_=>request with{Version="latest"}
        };
        var answer=Run(request);Assert.Equal(ExitCodes.UsageError,answer.Exit);Assert.Null(answer.Json["data"]);
    }
}

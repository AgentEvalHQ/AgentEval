// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using AgentEval.Cli;
using AgentEval.Indexing;
using AgentEval.MissionControl.Core;
using AgentEval.Results;

namespace AgentEval.Tests.Cli;

public sealed partial class EvidenceCommandTests
{
    [Fact]
    public void Query_Lineage_RetainsExactTrialLinksAndMatchesCoreWithTheCapturedRunHash()
    {
        var run=WriteComparisonRun("repeated",true,3);
        var service=new LineageQueryService(new SqliteEvidenceSourceLookup(new(){DatabasePath=Database}),new AefLineageReader(),[Root]);
        var expected=service.Read(new(run.Id,AefTime.Parse(At))).Data!;
        var request=Request("lineage") with{SourceIds=[run.Id],At=At,ExpectedInstance=expected.Binding.IndexInstanceId,
            ExpectedGeneration=expected.Binding.IndexGeneration,ExpectedRun=expected.Binding.RunHash,ExpectedData=QueryReportJson.Digest(expected)};
        var actual=Run(request);Assert.Equal(ExitCodes.Success,actual.Exit);
        Assert.True(JsonNode.DeepEquals(QueryReportJson.Encode(expected),actual.Json["data"]));
        Assert.Equal(3,actual.Json["data"]!["graph"]!["edges"]!.AsArray().Count(e=>(string?)e!["kind"]=="rollup-trial"));
        var stale=Run(request with{ExpectedRun=new string('e',64)});Assert.Null(stale.Json["data"]);Assert.Equal("staleCursor",(string?)stale.Json["state"]);
        var changed=Run(request with{ExpectedData=new string('e',64)});Assert.Equal("query-data-changed",(string?)changed.Json["code"]);Assert.Null(changed.Json["data"]);
    }
    [Theory]
    [InlineData("no-time")]
    [InlineData("two-sources")]
    [InlineData("result-selector")]
    [InlineData("strict")]
    [InlineData("run-without-revision")]
    [InlineData("run-on-sources")]
    public void Query_LineageInvalidSelectors_RefuseWithoutAHiddenFallback(string kind)
    {
        var run=WriteComparisonRun("repeated",true,3);var request=Request("lineage") with{SourceIds=[run.Id],At=At};
        request=kind switch
        {
            "no-time"=>request with{At=null},"two-sources"=>request with{SourceIds=[run.Id,run.Id]},
            "result-selector"=>request with{ResultId="r_test"},"strict"=>request with{Strict=true},
            "run-without-revision"=>request with{ExpectedRun=new string('e',64)},_=>Request() with{ExpectedRun=new string('e',64)},
        };
        var result=Run(request);Assert.Equal(ExitCodes.UsageError,result.Exit);Assert.Null(result.Json["data"]);
    }
}

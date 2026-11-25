using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Cli;
using AgentEval.Cli.Commands;
using AgentEval.Indexing;
using AgentEval.MissionControl.Core;
using AgentEval.Models;
using AgentEval.Results.Adapters.Comparison;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.Tests.Cli;

public sealed partial class EvidenceCommandTests
{
    // Synthetic unit results; these checks execute no provider or mocked network route.
    private (string Id, string Directory) WriteComparisonRun(string name, bool passed, int trials = 1)
    {
        var row = new DatasetTestCase { Id = "case", Input = "unit question", ExpectedOutput = "answer", PassingScore = 80 };
        var snapshot = Encoding.UTF8.GetBytes("""[{"id":"case","input":"unit question","expected":"answer","passingScore":80}]""");
        var options = EvalCommand.AefOptions(new EvalOptions
        {
            Dataset = new FileInfo(Path.Combine(_temporary, "dataset.json")), Format = "json", Subject = "agent:unit", SubjectVersion = "prompt:" + name, Runs = trials,
        }, "unit-model", AefTargetMode.Mocked, null, [row], snapshot);
        var started = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        using var session = AefEvalWriter.Start(Path.Combine(Root.Directory, name), options with { Seal = true, ContentCapture = AefContentCapture.On }, started,
            trials == 1 ? null : trials, trials == 1 ? null : AefEvalWriter.RequirePasses(.8, trials));
        for (var trial = 0; trial < trials; trial++)
            session.Add(new TestResult { TestName = "unit", Passed = passed, Score = passed ? 100 : 0 }, "case", 80);
        var directory = session.Complete(started.AddSeconds(1)).Directory;
        using var writer = new SqliteEvidenceIndexWriter(new() { DatabasePath = Database }, new SqliteEvidenceIndexSchema());
        writer.BindRoots([Root]);
        var id = writer.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId,
            Path.GetRelativePath(Root.Directory, directory).Replace('\\', '/'), directory)).SourceId;
        return (id, directory);
    }
    [Fact]
    public void Query_Compare_MatchesDirectCoreAndPreservesTheExactPairAndDataExpectation()
    {
        var left = WriteComparisonRun("baseline", false); var right = WriteComparisonRun("candidate", true);
        var service = new ComparisonQueryService(new SqliteEvidenceSourceLookup(new() { DatabasePath = Database }),
            new BoundedAefComparisonReader(new AefComparisonReader(), new SuiteIdentityReader()), new SuiteCompatibilityEvaluator(), [Root]);
        var expected = service.Compare(new(left.Id, right.Id)).Data!;
        var request = Request("compare") with
        {
            SourceIds = [left.Id, right.Id], ExpectedInstance = expected.Binding.IndexInstanceId, ExpectedGeneration = expected.Binding.IndexGeneration,
            ExpectedBaselineRun = expected.Binding.BaselineRunHash, ExpectedCandidateRun = expected.Binding.CandidateRunHash, ExpectedData = QueryReportJson.Digest(expected),
        };
        var actual = Run(request);
        Assert.Equal(ExitCodes.Success, actual.Exit); Assert.Equal("available", (string?)actual.Json["state"]);
        Assert.True(JsonNode.DeepEquals(QueryReportJson.Encode(expected), actual.Json["data"]));
        Assert.Equal("comparable", (string?)actual.Json["data"]!["verdict"]);
        var changed = Run(request with { ExpectedCandidateRun = new string('e', 64) });
        Assert.Equal("staleCursor", (string?)changed.Json["state"]); Assert.Null(changed.Json["data"]);
        var wrongData = Run(request with { ExpectedData = new string('0', 64) });
        Assert.Equal("query-data-changed", (string?)wrongData.Json["code"]); Assert.Null(wrongData.Json["data"]);
    }
    [Fact]
    public void Query_CompareStrict_ReportsAvailableRefusalWithExit13AndNoDeltas()
    {
        var left = WriteComparisonRun("baseline", false); var right = WriteComparisonRun("candidate", true);
        var actual = Run(Request("compare") with { SourceIds = [left.Id, right.Id], Strict = true });
        Assert.Equal(ExitCodes.Incomparable, actual.Exit); Assert.Equal("available", (string?)actual.Json["state"]);
        Assert.Equal("incomparable", (string?)actual.Json["data"]!["verdict"]);
        Assert.True((bool)actual.Json["data"]!["strict"]!); Assert.Null(actual.Json["data"]!["recovered"]);
        Assert.All(actual.Json["data"]!["cases"]!.AsArray(), item => Assert.Null(item!["delta"]));
    }
    [Fact]
    public void Query_RecordedRepeats_UsesTheSameConditionalIntervalsAndCensusAsCore()
    {
        var left = WriteComparisonRun("baseline",false,3); var right = WriteComparisonRun("candidate",true,3);
        var service = new ComparisonQueryService(new SqliteEvidenceSourceLookup(new(){DatabasePath=Database}),
            new BoundedAefComparisonReader(new AefComparisonReader(),new SuiteIdentityReader()),new SuiteCompatibilityEvaluator(),[Root]);
        var expected = service.Compare(new(left.Id,right.Id)).Data!;
        var result = Run(Request("compare") with {SourceIds=[left.Id,right.Id]});
        Assert.Equal(ExitCodes.Success,result.Exit);Assert.True(JsonNode.DeepEquals(QueryReportJson.Encode(expected),result.Json["data"]));
        var row = result.Json["data"]!["cases"]![0]!;
        Assert.Equal(3,(int)row["baseline"]!["uncertainty"]!["census"]!["observed"]!);
        Assert.Equal("interval-contains-zero",(string?)row["uncertainty"]!["scoreDifference"]!["resolution"]);
        Assert.Equal(.95,(double)row["uncertainty"]!["scoreDifference"]!["interval"]!["level"]!);
        var strict = Run(Request("compare") with {SourceIds=[left.Id,right.Id],Strict=true});
        Assert.Equal(ExitCodes.Incomparable,strict.Exit);
        Assert.Null(strict.Json["data"]!["cases"]![0]!["uncertainty"]!["scoreDifference"]!["interval"]);
        Assert.Null(strict.Json["data"]!["cases"]![0]!["uncertainty"]!["passRateDifference"]!["value"]);
    }
    [Fact]
    public void Query_CompareTamperOrNewIndexGeneration_ClearsTheEntirePriorReport()
    {
        var left = WriteComparisonRun("baseline", false); var right = WriteComparisonRun("candidate", true);
        var request = Request("compare") with { SourceIds = [left.Id, right.Id] };
        var before = Run(request);
        WriteRun("new-index-source");
        var stale = Run(request with { ExpectedInstance = (string?)before.Json["index"]!["instanceId"], ExpectedGeneration = (long?)before.Json["index"]!["generation"] });
        Assert.Equal("staleCursor", (string?)stale.Json["state"]); Assert.Null(stale.Json["data"]);
        File.AppendAllText(Path.Combine(left.Directory, "results.ndjson"), " ");
        var tampered = Run(request); Assert.Equal("unavailable", (string?)tampered.Json["state"]); Assert.Null(tampered.Json["data"]);
        Assert.DoesNotContain(_temporary, tampered.Json.ToJsonString());
    }
    [Theory]
    [InlineData("one-source")]
    [InlineData("view-time")]
    [InlineData("partial-hash")]
    [InlineData("hash-without-revision")]
    [InlineData("strict-on-sources")]
    public void Query_InvalidCompareSelectors_RefuseWithoutBroaderFallback(string kind)
    {
        var left = WriteComparisonRun("baseline", false); var right = WriteComparisonRun("candidate", true);
        var request = Request("compare") with { SourceIds = [left.Id, right.Id] };
        request = kind switch
        {
            "one-source" => request with { SourceIds = [left.Id] },
            "view-time" => request with { At = At },
            "partial-hash" => request with { ExpectedBaselineRun = new string('a', 64) },
            "hash-without-revision" => request with { ExpectedBaselineRun = new string('a', 64), ExpectedCandidateRun = new string('b', 64) },
            _ => Request() with { Strict = true },
        };
        var result = Run(request); Assert.Equal(ExitCodes.UsageError, result.Exit); Assert.Null(result.Json["data"]);
    }
}

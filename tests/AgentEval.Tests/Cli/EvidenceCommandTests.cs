using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Cli;
using AgentEval.Cli.Commands;
using AgentEval.Indexing;
using AgentEval.MissionControl.Core;
using AgentEval.Results.Requirements;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.Tests.Cli;

public sealed partial class EvidenceCommandTests : IDisposable
{
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "ae-query-cli-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_temporary, "derived.sqlite");
    private EvidenceIndexRoot Root => new("local", Path.Combine(_temporary, "evidence"), IndexedEvidenceKind.Aef);
    private const string At = "2026-10-02T16:00:00Z";
    private EvidenceCommand.Request Request(string verb = "sources", string? source = null) => new()
    { Verb = verb, Index = Database, RootIds = [Root.RootId], RootPaths = [Root.Directory], SourceIds = source is null ? [] : [source] };
    private static (int Exit, JsonNode Json) Run(EvidenceCommand.Request request)
    { var writer = new StringWriter(); var exit = EvidenceCommand.Run(request, writer); return (exit, JsonNode.Parse(writer.ToString())!); }

    [Fact]
    public void Query_MissingIndex_ReturnsUnavailableWithoutCreatingStorage()
    {
        var result = Run(new() { Index = Database });
        Assert.Equal(ExitCodes.RuntimeError, result.Exit); Assert.Equal("unavailable", (string?)result.Json["state"]);
        Assert.Null(result.Json["data"]); Assert.False(Directory.Exists(_temporary));
    }

    [Fact]
    public void Query_ExplicitPagesAndSnapshot_MatchTheDirectReaderAndNeverAutoTraverse()
    {
        var first = WriteRun("first"); WriteRun("second");
        var direct = new EvidenceQueryService(new SqliteEvidenceSourceReader(new() { DatabasePath = Database }), new SqliteEvidenceDetailReader(new() { DatabasePath = Database }));
        var expected = direct.Sources(new(PageSize: 1)); var result = Run(Request() with { PageSize = 1 });
        Assert.Equal(ExitCodes.Success, result.Exit);
        Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(expected.Data, EvidenceCommand.Json), result.Json["data"]));
        Assert.NotNull(result.Json["data"]!["nextCursor"]);
        var next = Run(Request() with { PageSize = 1, Cursor = (string?)result.Json["data"]!["nextCursor"], ExpectedInstance = expected.Data!.InstanceId, ExpectedGeneration = expected.Data.Generation });
        Assert.Equal(ExitCodes.Success, next.Exit); Assert.Single(next.Json["data"]!["items"]!.AsArray()); Assert.Null(next.Json["data"]!["nextCursor"]);
        Assert.NotNull(first.Id);
    }

    [Fact]
    public void Query_StaleExpectationOrContinuation_EmitsNoOldPage()
    {
        WriteRun("first"); WriteRun("second"); var page = Run(Request() with { PageSize = 1 }).Json;
        WriteRun("third");
        var expected = Run(Request() with { ExpectedInstance = (string?)page["index"]!["instanceId"], ExpectedGeneration = (long?)page["index"]!["generation"] });
        Assert.Equal("staleCursor", (string?)expected.Json["state"]); Assert.Null(expected.Json["data"]);
        var cursor = Run(Request() with { PageSize = 1, Cursor = (string?)page["data"]!["nextCursor"] });
        Assert.Equal("staleCursor", (string?)cursor.Json["state"]); Assert.Null(cursor.Json["data"]);
    }

    [Fact]
    public void Query_VerifiedResult_MatchesDirectServiceAndRefusesTampering()
    {
        var (id, resultId, directory) = WriteRun("first");
        var direct = new ResultDetailQueryService(new SqliteEvidenceSourceLookup(new() { DatabasePath = Database }), new AefResultDetailReader(), [Root]);
        var expected = direct.Result(id, resultId, AgentEval.Results.AefTime.Parse(At));
        var result = Run(Request("result", id) with { ResultId = resultId, At = At });
        Assert.Equal(ExitCodes.Success, result.Exit);
        Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(expected.Data, EvidenceCommand.Json), result.Json["data"]));
        File.AppendAllText(Path.Combine(directory, "results.ndjson"), "\n");
        var tampered = Run(Request("result", id) with { ResultId = resultId, At = At });
        Assert.Equal("unavailable", (string?)tampered.Json["state"]); Assert.Null(tampered.Json["data"]);
        Assert.DoesNotContain(directory, tampered.Json.ToJsonString());
    }

    [Fact]
    public void Query_ExactSubjectAndAuthority_PreservesFailureAndRefusesChangedCatalogue()
    {
        var (id, _, _) = WriteRun("first");
        var catalogue = Path.Combine(_temporary, "catalogue.json");
        File.WriteAllText(catalogue, """{"schemaVersion":"1.0","requirements":[{"id":"team:quality","selector":{"lane":"quality","metric":"m","path":"quality"},"acceptance":{"kind":"threshold","operator":">=","value":0.8},"aggregation":{"kind":"all","missing":"not_measured"},"freshnessSeconds":86400}]}""");
        var digest = new RequirementCatalogueReader().Read(File.ReadAllBytes(catalogue)).Digest;
        var request = Request("requirements", id) with { Catalogue = catalogue, Subject = "agent:query", Version = "git:exact", At = At,
            ExpectedCatalogue = digest, ExpectedPolicy = RequirementEvidenceReader.PolicyDigest(null) };
        var result = Run(request); Assert.Equal(ExitCodes.Success, result.Exit); // Query success is not a passed requirement.
        Assert.Equal("not_met", (string?)result.Json["data"]!["requirements"]![0]!["status"]);
        Assert.Equal("git:exact", (string?)result.Json["data"]!["subject"]!["version"]);
        var wrong = Run(request with { Version = "git:different" }); Assert.Equal("not_measured", (string?)wrong.Json["data"]!["requirements"]![0]!["status"]);
        File.AppendAllText(catalogue, " ");
        var changed = Run(request); Assert.Equal("authority-changed", (string?)changed.Json["code"]); Assert.Null(changed.Json["data"]);
    }

    [Fact]
    public void Query_SuiteMetadataAndConfiguredCheckpoint_PreserveAbsenceAndManifestIdentity()
    {
        var (id, _, _) = WriteRun("first");
        var suite = Run(Request("suite", id));
        Assert.Equal("agent:query", (string?)suite.Json["data"]!["identity"]!["subjectRef"]);
        Assert.Equal("git:exact", (string?)suite.Json["data"]!["identity"]!["subjectVersion"]);
        Assert.Null(suite.Json["data"]!["identity"]!["definition"]);
        var manifest = Path.Combine(_temporary, "checkpoint.json");
        File.WriteAllText(manifest, """{"schemaVersion":"1.0","checkpointId":"cp_query","subject":{"ref":"agent:query","version":"git:exact"},"state":"draft","lanes":[{"lane":"quality","blocking":true,"rule":{"kind":"threshold","lane":"quality","metric":"m","path":"quality","op":">=","value":0.8},"runs":[]}]}""");
        var config = new JsonObject { ["id"] = "selected", ["manifest"] = manifest }.ToJsonString();
        var digest = new ConfiguredCheckpoint("selected", File.ReadAllBytes(manifest)).Descriptor.ManifestDigest;
        var listed = Run(Request("checkpoints") with { CheckpointConfigs = [config] });
        Assert.Equal(ExitCodes.Success, listed.Exit); Assert.Equal(digest, (string?)listed.Json["data"]![0]!["manifestDigest"]);
        var read = Request("checkpoint", id) with { CheckpointConfigs = [config], CheckpointId = "selected", At = At, ExpectedManifest = digest };
        var explanation = Run(read); Assert.Equal(ExitCodes.Success, explanation.Exit);
        Assert.False((bool)explanation.Json["data"]!["explanation"]!["signatureChecked"]!);
        File.AppendAllText(manifest, " "); var changed = Run(read);
        Assert.Equal("checkpoint-changed", (string?)changed.Json["code"]); Assert.Null(changed.Json["data"]);
    }

    [Fact]
    public void Query_ExpectedReportData_RefusesChangedOutcomeWithoutReturningReplacementData()
    {
        WriteRun("first");
        var direct = new SqliteEvidenceSourceReader(new() { DatabasePath = Database }).Read(new(PageSize: 50));
        var exact = Run(Request() with { ExpectedData = QueryReportJson.Digest(direct) });
        Assert.Equal(ExitCodes.Success, exact.Exit);
        var wrong = Run(Request() with { ExpectedData = new string('0', 64) });
        Assert.Equal("query-data-changed", (string?)wrong.Json["code"]); Assert.Null(wrong.Json["data"]);
        Assert.Equal(QueryReportJson.Digest(new JsonObject { ["b"] = 2, ["a"] = 1 }), QueryReportJson.Digest(new JsonObject { ["a"] = 1, ["b"] = 2 }));
        Assert.NotEqual(QueryReportJson.Digest(new JsonArray(1, 2)), QueryReportJson.Digest(new JsonArray(2, 1)));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("roots")]
    [InlineData("expectation")]
    [InlineData("irrelevant")]
    [InlineData("page")]
    [InlineData("policy")]
    public void Query_InvalidConfigurationOrSelection_RefusesWithoutEvidenceWrites(string kind)
    {
        var (id, _, directory) = WriteRun("first"); var bytes = File.ReadAllBytes(Path.Combine(directory, "run.json"));
        var request = Request() with { };
        request = kind switch
        {
            "relative" => request with { Index = "relative.sqlite" },
            "roots" => request with { RootPaths = [] },
            "expectation" => request with { ExpectedGeneration = 1 },
            "irrelevant" => request with { SourceIds = [id] },
            "page" => request with { PageSize = 501 },
            _ => request with { ExpectedPolicy = new string('0', 64) }
        };
        var result = Run(request); Assert.Equal(ExitCodes.UsageError, result.Exit); Assert.Null(result.Json["data"]);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(directory, "run.json")));
    }

    [Fact]
    public void CommandTree_ParsesEveryQueryVerbAndExactRootValuesWithoutPrivateProfileCoupling()
    {
        foreach (var verb in new[] { "sources", "results", "metrics", "spans", "fields", "suite", "result", "requirements", "checkpoints", "checkpoint", "compare", "lineage", "trace" })
        {
            var parsed = CliCommandTree.Build().Root.Parse(["evidence", verb, "--index=" + Database, "--root-id=an=id", "--root-path=" + Root.Directory, "--json"]);
            Assert.Empty(parsed.Errors); Assert.Equal(verb, parsed.CommandResult.Command.Name);
        }
    }

    [Fact]
    public void CommandTree_ArgumentsFile_PreservesTokensWithoutShellParsingOrNestedFiles()
    {
        Directory.CreateDirectory(_temporary); var file = Path.Combine(_temporary, "query.json");
        var expected = Path.Combine(_temporary, "space ' $() directory", "index.sqlite");
        var arguments = new[] { "--index=" + expected, "--subject=agent:quoted", "--version=v\"quoted\"", "--json" };
        File.WriteAllText(file, JsonSerializer.Serialize(new { schemaVersion = "1", arguments }));
        Assert.Equal(arguments, EvidenceCommand.ReadArgumentsFile(file));
        var parsed = CliCommandTree.Build().Root.Parse(["evidence", "sources", "--arguments-file=" + file]); Assert.Empty(parsed.Errors);
        File.WriteAllText(file, JsonSerializer.Serialize(new { schemaVersion = "1", arguments = new[] { "@another-file" } }));
        Assert.Throws<ArgumentException>(() => EvidenceCommand.ReadArgumentsFile(file));
    }

    private (string Id, string ResultId, string Directory) WriteRun(string name)
    {
        var directory = Path.Combine(Root.Directory, name); var start = DateTimeOffset.Parse("2026-10-02T14:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var producer = AefRunWriter.Create(directory, new AefRunHeader { RunId = name, Producer = new() { Name = "query-cli-test", Version = "1" },
            Subject = new() { Ref = "agent:query", Kind = AefSubjectKind.Agent, Version = "git:exact" }, StartedAt = start, ContentCapture = AefContentCapture.Off,
            Execution = new() { TargetMode = AefTargetMode.Live } });
        producer.SetMetrics([new() { Id = "m", Kind = AefMetricKind.Score, Direction = AefMetricDirection.HigherBetter, Scale = AefScale.Between(0, 1) }]);
        var resultId = producer.AddResult(new() { CaseId = "one", Path = "quality", Evaluator = new("code:q"), State = AefState.Failed, Scores = [new() { Metric = "m", Value = 0.4 }] }).ResultId;
        producer.SetSummary(new() { Lanes = [new("quality", [new() { Metric = "m", Path = "quality" }])] });
        producer.Close(AefRunStatus.Completed, start.AddMinutes(1)); AefSealer.Seal(directory, new());
        using var writer = new SqliteEvidenceIndexWriter(new() { DatabasePath = Database }, new SqliteEvidenceIndexSchema());
        writer.BindRoots([Root]); var id = writer.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId, name, directory)).SourceId;
        return (id, resultId, directory);
    }
    public void Dispose()
    {
        var actual = Path.GetFullPath(_temporary); var allowed = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!actual.StartsWith(allowed, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Cleanup escaped temporary storage.");
        if (Directory.Exists(actual)) Directory.Delete(actual, true);
    }
}

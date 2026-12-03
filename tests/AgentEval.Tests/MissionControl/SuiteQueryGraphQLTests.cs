// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

#if NET10_0_OR_GREATER
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Indexing;
using AgentEval.MissionControl.GraphQL;
using AgentEval.MissionControl.Core;
using Microsoft.Extensions.DependencyInjection;
using System.Globalization;
using AgentEval.Results;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace AgentEval.Tests.MissionControl;

public sealed partial class SuiteQueryGraphQLTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ae-suite-http-" + Guid.NewGuid().ToString("N"));
    private EvidenceIndexRoot Root => new("root", Path.Combine(_root, "evidence"), IndexedEvidenceKind.Aef);
    private string Database => Path.Combine(_root, "index.sqlite");
    public SuiteQueryGraphQLTests() => Directory.CreateDirectory(Root.Directory);
    private WebApplicationFactory<Query> Factory(bool enabled = true, bool roots = true, string? directory = null,
        string? catalogue = null, string? policy = null, int maxSources = 8, string? checkpoint = null, string? checkpointEnvelope = null) =>
        new WebApplicationFactory<Query>().WithWebHostBuilder(builder =>
        {
            LoopbackTestConnection.Configure(builder);
            builder.UseSetting("AgentEval:Queries:Enabled", enabled.ToString());
            builder.UseSetting("AgentEval:Queries:IndexPath", Database);
            builder.UseSetting("AgentEval:Root", _root);
            if (catalogue is not null) builder.UseSetting("AgentEval:Queries:CataloguePath", catalogue);
            if (policy is not null) builder.UseSetting("AgentEval:Queries:TrustPolicyPath", policy);
            if (checkpoint is not null)
            {
                builder.UseSetting("AgentEval:Queries:Checkpoints:0:Id", "release");
                builder.UseSetting("AgentEval:Queries:Checkpoints:0:ManifestPath", checkpoint);
                if (checkpointEnvelope is not null) builder.UseSetting("AgentEval:Queries:Checkpoints:0:EnvelopePath", checkpointEnvelope);
            }
            builder.UseSetting("AgentEval:Queries:GovernanceLimits:MaxSources", maxSources.ToString());
            if (roots)
            {
                builder.UseSetting("AgentEval:Queries:AefRoots:0:RootId", "root");
                builder.UseSetting("AgentEval:Queries:AefRoots:0:Directory", directory ?? Root.Directory);
            }
        });
    private static async Task<JsonDocument> Read(HttpClient client, string query)
    {
        using var response = await client.PostAsJsonAsync("/graphql", new { query });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        var json = JsonDocument.Parse(body);
        Assert.False(json.RootElement.TryGetProperty("errors", out _), json.RootElement.ToString());
        return json;
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SuiteQueries_DisabledOrWithoutRoots_ReturnNotConfigured(bool enabled, bool roots)
    {
        using var factory = Factory(enabled, roots); using var client = factory.CreateClient();
        using var json = await Read(client, "{ evidenceSuite(sourceId:\"none\") { state code } evidenceSuiteComparison(baselineSourceId:\"a\",candidateSourceId:\"b\") { state code } }");
        foreach (var field in json.RootElement.GetProperty("data").EnumerateObject())
        {
            Assert.Equal("NOT_CONFIGURED", field.Value.GetProperty("state").GetString());
            Assert.Equal("not-configured", field.Value.GetProperty("code").GetString());
        }
        Assert.False(File.Exists(Database));
    }

    [Theory]
    [InlineData(true, true, 0.8, true, "same-definition")]
    [InlineData(true, false, 0.9, false, "definition-mismatch")]
    [InlineData(false, false, 0.8, false, "generated-content")]
    public async Task SuiteComparison_SealedEvidence_PreservesIdentitySemantics(bool frozen, bool aborted, double threshold, bool compatible, string reason)
    {
        using var writer = new SqliteEvidenceIndexWriter(new() { DatabasePath = Database }, new SqliteEvidenceIndexSchema());
        writer.BindRoots([Root]);
        var baseline = WriteDefinition(writer, "baseline", true, false);
        var candidate = WriteDefinition(writer, "candidate", frozen, aborted, threshold);
        using var factory = Factory(); using var client = factory.CreateClient();
        using var json = await Read(client, $$"""
            { evidenceSuiteComparison(baselineSourceId:"{{baseline}}",candidateSourceId:"{{candidate}}") {
              state code data { compatible reason description
                baseline { sourceId indexInstanceId indexGeneration runHash runId runStatus scope suiteRef suiteVersion contentDigest definitionDigest frozen subjectRef subjectKind subjectVersion }
                candidate { sourceId indexInstanceId indexGeneration runHash runId runStatus scope suiteRef suiteVersion contentDigest definitionDigest frozen subjectRef subjectKind subjectVersion } } } }
            """);
        var outcome = json.RootElement.GetProperty("data").GetProperty("evidenceSuiteComparison");
        Assert.Equal("AVAILABLE", outcome.GetProperty("state").GetString());
        var data = outcome.GetProperty("data");
        var direct = factory.Services.GetRequiredService<ISuiteQueryService>().Compare(baseline, candidate);
        Assert.Equal(QueryState.Available, direct.State);
        var expected = new JsonObject
        {
            ["compatible"] = direct.Data!.Compatibility.Compatible, ["reason"] = direct.Data.Compatibility.Reason,
            ["description"] = direct.Data.Compatibility.Description,
            ["baseline"] = IdentityJson(direct.Data.Baseline), ["candidate"] = IdentityJson(direct.Data.Candidate)
        };
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(data.GetRawText())), "Complete suite comparison must match the direct service.");
        using var identityResponse = await Read(client, $$"""
            { evidenceSuite(sourceId:"{{baseline}}") { state code data {
              sourceId indexInstanceId indexGeneration runHash runId runStatus scope suiteRef suiteVersion contentDigest definitionDigest frozen subjectRef subjectKind subjectVersion } } }
            """);
        var identity = factory.Services.GetRequiredService<ISuiteQueryService>().Identity(baseline);
        Assert.True(JsonNode.DeepEquals(IdentityJson(identity.Data!), JsonNode.Parse(identityResponse.RootElement
            .GetProperty("data").GetProperty("evidenceSuite").GetProperty("data").GetRawText())));
        Assert.Equal(compatible, data.GetProperty("compatible").GetBoolean());
        Assert.Equal(reason, data.GetProperty("reason").GetString());
        Assert.Equal("completed", data.GetProperty("baseline").GetProperty("runStatus").GetString());
        Assert.Equal(aborted ? "aborted" : "completed", data.GetProperty("candidate").GetProperty("runStatus").GetString());
        Assert.Equal(data.GetProperty("baseline").GetProperty("indexGeneration").GetString(), data.GetProperty("candidate").GetProperty("indexGeneration").GetString());
        using var schema = await Read(client, "{ __type(name:\"SuiteIdentityView\") { fields { name } } }");
        var fields = schema.RootElement.GetProperty("data").GetProperty("__type").GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToArray();
        Assert.DoesNotContain("directory", fields); Assert.DoesNotContain("definition", fields);
    }

    [Fact]
    public async Task SuiteIdentity_SubjectBinding_MatchesTheVerifiedInProcessSnapshot()
    {
        using var writer = new SqliteEvidenceIndexWriter(new() { DatabasePath = Database }, new SqliteEvidenceIndexSchema());
        writer.BindRoots([Root]); var id = WriteDefinition(writer, "subject", true, false);
        using var factory = Factory(); using var client = factory.CreateClient();
        using var response = await Read(client, $$"""
            { evidenceSuite(sourceId:"{{id}}") { state code data { subjectRef subjectKind subjectVersion runHash } } }
            """);
        var data = response.RootElement.GetProperty("data").GetProperty("evidenceSuite").GetProperty("data");
        var identity = factory.Services.GetRequiredService<ISuiteQueryService>().Identity(id).Data!.Identity;
        Assert.Equal(identity.SubjectRef, data.GetProperty("subjectRef").GetString());
        Assert.Equal(identity.SubjectKind, data.GetProperty("subjectKind").GetString());
        Assert.Equal(identity.SubjectVersion, data.GetProperty("subjectVersion").GetString());
        Assert.Equal(identity.RunHash, data.GetProperty("runHash").GetString());
    }

    [Fact]
    public async Task SuiteIdentity_ChangedBindingOrTamperedEvidence_RefusesWithoutPhysicalPaths()
    {
        using var writer = new SqliteEvidenceIndexWriter(new() { DatabasePath = Database }, new SqliteEvidenceIndexSchema());
        writer.BindRoots([Root]); var id = WriteDefinition(writer, "run", true, false);
        var alternate = Path.Combine(_root, "alternate"); Directory.CreateDirectory(alternate);
        using (var factory = Factory(directory: alternate))
        using (var client = factory.CreateClient())
        using (var json = await Read(client, $$"""{ evidenceSuite(sourceId:"{{id}}") { state code data { runHash } } }"""))
        {
            var outcome = json.RootElement.GetProperty("data").GetProperty("evidenceSuite");
            Assert.Equal("UNAVAILABLE", outcome.GetProperty("state").GetString());
            Assert.Equal("root-binding-mismatch", outcome.GetProperty("code").GetString());
            Assert.Equal(JsonValueKind.Null, outcome.GetProperty("data").ValueKind);
        }
        File.AppendAllText(Path.Combine(Root.Directory, "run", "run.json"), " ");
        using var configured = Factory(); using var http = configured.CreateClient();
        using var tampered = await Read(http, $$"""{ evidenceSuite(sourceId:"{{id}}") { state code data { runHash } } }""");
        var refusal = tampered.RootElement.GetProperty("data").GetProperty("evidenceSuite");
        Assert.Equal("UNAVAILABLE", refusal.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, refusal.GetProperty("data").ValueKind);
        Assert.DoesNotContain(_root, tampered.RootElement.ToString());
    }

    [Fact]
    public async Task ResultDetail_SealedOverrideAndUnsealedTail_PreserveVerifiedViewsAndExactTime()
    {
        using var writer = new SqliteEvidenceIndexWriter(new() { DatabasePath = Database }, new SqliteEvidenceIndexSchema());
        writer.BindRoots([Root]); var id = WriteDefinition(writer, "detail", true, false);
        var resultId = new SqliteEvidenceDetailReader(new() { DatabasePath = Database }).ReadResults(new(id)).Items[0].ResultId;
        const string at = "2026-10-14T00:00:00.123456789Z";
        var query = $$"""
            { evidenceResultDetail(sourceId:"{{id}}",resultId:"{{resultId}}",at:"{{at}}") { state code data {
              sourceId indexInstanceId indexGeneration runHash snapshotDigest policyDigest overlayView at resultId sealedJson sealedState effectiveState
              overrideEvent unsealedEvents reviews { target status event } assurance { event shown }
              decisions { line event kind target at identity assurance state reason current } } } }
            """;
        using var factory = Factory(); using var client = factory.CreateClient();
        using var before = await Read(client, query);
        var original = before.RootElement.GetProperty("data").GetProperty("evidenceResultDetail").GetProperty("data");
        AssertDetailParity(factory, id, resultId, at, original);
        var overlay = AefOverlayWriter.Open(Path.Combine(Root.Directory, "detail"));
        var superseded = overlay.Append(new AefOverlayEvent
        {
            Kind = AefOverlayKind.Override, Target = new() { Result = resultId },
            By = new("reviewer:earlier", AefAssurance.Authenticated), At = AefTime.Parse("2026-10-15T00:00:00Z"),
            State = AefState.Failed, Reason = "earlier file entry with later declared time"
        });
        var changed = overlay.Append(new AefOverlayEvent
        {
            Kind = AefOverlayKind.Override, Target = new() { Result = resultId },
            By = new("reviewer:http", AefAssurance.Authenticated), At = AefTime.Parse(at),
            State = AefState.Warn, Reason = "sealed review"
        });
        overlay.SealBatch();
        overlay.Append(new AefOverlayEvent
        {
            Kind = AefOverlayKind.Override, Target = new() { Result = resultId },
            By = new("reviewer:http", AefAssurance.SelfAttested), At = AefTime.Parse(at),
            State = AefState.Failed, Reason = "unsealed review"
        });
        using var after = await Read(client, query);
        var outcome = after.RootElement.GetProperty("data").GetProperty("evidenceResultDetail");
        Assert.Equal("AVAILABLE", outcome.GetProperty("state").GetString());
        var detail = outcome.GetProperty("data");
        AssertDetailParity(factory, id, resultId, at, detail);
        Assert.Equal(at, detail.GetProperty("at").GetString());
        Assert.Equal(original.GetProperty("sealedJson").GetString(), detail.GetProperty("sealedJson").GetString());
        Assert.Equal("passed", detail.GetProperty("sealedState").GetString());
        Assert.Equal("warn", detail.GetProperty("effectiveState").GetString());
        Assert.Equal(changed, detail.GetProperty("overrideEvent").GetString());
        var decisions = detail.GetProperty("decisions").EnumerateArray().ToArray();
        Assert.Equal(2, decisions.Length);
        Assert.Equal(superseded, decisions[0].GetProperty("event").GetString());
        Assert.Equal(1, decisions[0].GetProperty("line").GetInt32());
        Assert.False(decisions[0].GetProperty("current").GetBoolean());
        Assert.Equal("2026-10-15T00:00:00Z", decisions[0].GetProperty("at").GetString());
        Assert.Equal("self-attested", decisions[0].GetProperty("assurance").GetString());
        Assert.Equal(changed, decisions[1].GetProperty("event").GetString());
        Assert.True(decisions[1].GetProperty("current").GetBoolean());
        Assert.Equal("sealed review", decisions[1].GetProperty("reason").GetString());
        Assert.Equal(resultId, decisions[1].GetProperty("target").GetString());
        Assert.Equal(1, detail.GetProperty("unsealedEvents").GetInt32());
        Assert.Equal("self-attested", Assert.Single(detail.GetProperty("assurance").EnumerateArray()).GetProperty("shown").GetString());
        Assert.Equal(original.GetProperty("runHash").GetString(), detail.GetProperty("runHash").GetString());
        Assert.NotEqual(original.GetProperty("snapshotDigest").GetString(), detail.GetProperty("snapshotDigest").GetString());
        Assert.DoesNotContain(_root, after.RootElement.ToString());
        File.WriteAllText(Path.Combine(Root.Directory, "detail", "overlays", "seal-0001.json"), "{}");
        using var corrupt = await Read(client, query);
        var refused = corrupt.RootElement.GetProperty("data").GetProperty("evidenceResultDetail");
        Assert.Equal("UNAVAILABLE", refused.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, refused.GetProperty("data").ValueKind);
    }

    [Fact]
    public async Task ResultDetail_InvalidTimeMissingResultAndOversizedDetail_ReturnTypedRefusals()
    {
        using var writer = new SqliteEvidenceIndexWriter(new() { DatabasePath = Database }, new SqliteEvidenceIndexSchema());
        writer.BindRoots([Root]); var id = WriteDefinition(writer, "large-detail", true, false, padding: new string('x', 2 << 20));
        var resultId = new SqliteEvidenceDetailReader(new() { DatabasePath = Database }).ReadResults(new(id)).Items[0].ResultId;
        using var factory = Factory(); using var client = factory.CreateClient();
        using var json = await Read(client, $$"""
            { invalid:evidenceResultDetail(sourceId:"{{id}}",resultId:"{{resultId}}",at:"2026-02-30T00:00:00Z") { state code data { resultId } }
              missing:evidenceResultDetail(sourceId:"{{id}}",resultId:"missing",at:"2026-10-14T00:00:00Z") { state code data { resultId } }
              large:evidenceResultDetail(sourceId:"{{id}}",resultId:"{{resultId}}",at:"2026-10-14T00:00:00Z") { state code data { resultId } } }
            """);
        var data = json.RootElement.GetProperty("data");
        Assert.Equal("INVALID_REQUEST", data.GetProperty("invalid").GetProperty("state").GetString());
        Assert.Equal("NOT_FOUND", data.GetProperty("missing").GetProperty("state").GetString());
        Assert.Equal("RESOURCE_LIMIT", data.GetProperty("large").GetProperty("state").GetString());
        foreach (var field in data.EnumerateObject()) Assert.Equal(JsonValueKind.Null, field.Value.GetProperty("data").ValueKind);
    }

    [Fact]
    public async Task ResultDetail_DecisionHistory_RetainsRunReviewsAndEstablishedSignerAssurance()
    {
        using var writer = new SqliteEvidenceIndexWriter(new() { DatabasePath = Database }, new SqliteEvidenceIndexSchema());
        writer.BindRoots([Root]); var id = WriteDefinition(writer, "history", true, false);
        var resultId = new SqliteEvidenceDetailReader(new() { DatabasePath = Database }).ReadResults(new(id)).Items[0].ResultId;
        using var signer = AgentEval.Results.Signatures.EcdsaP256Signer.Generate();
        var overlay = AefOverlayWriter.Open(Path.Combine(Root.Directory, "history"));
        string Append(AefOverlayKind kind, AefOverlayTarget target, string identity) => overlay.Append(new AefOverlayEvent
        {
            Kind = kind, Target = target, By = new(identity, AefAssurance.Authenticated),
            At = AefTime.Parse("2026-10-01T11:00:00.123456789Z"), Reason = "recorded review"
        });
        var earlier = Append(AefOverlayKind.Approve, AefOverlayTarget.TheRun, "reviewer:history");
        var latest = Append(AefOverlayKind.Reject, AefOverlayTarget.TheRun, "reviewer:other");
        var resultReview = Append(AefOverlayKind.Approve, new() { Result = resultId }, "reviewer:history");
        Append(AefOverlayKind.Annotate, AefOverlayTarget.TheRun, "reviewer:history");
        overlay.SealBatch(signer);
        Append(AefOverlayKind.Reject, new() { Result = resultId }, "reviewer:history");
        var policyPath = Path.Combine(_root, "history-policy.json");
        File.WriteAllText(policyPath, new AgentEval.Results.Signatures.TrustPolicy([
            new AgentEval.Results.Signatures.TrustedKey("reviewer:history", signer.PublicKey)
        ]).ToJson().ToJsonString());
        using var factory = Factory(policy: policyPath); using var client = factory.CreateClient();
        using var json = await Read(client, $$"""
            { evidenceResultDetail(sourceId:"{{id}}",resultId:"{{resultId}}",at:"2026-10-02T00:00:00Z") {
              state data { unsealedEvents decisions { line event kind target at identity assurance state reason current } } } }
            """);
        var outcome = json.RootElement.GetProperty("data").GetProperty("evidenceResultDetail");
        Assert.Equal("AVAILABLE", outcome.GetProperty("state").GetString());
        var detail = outcome.GetProperty("data");
        var rows = detail.GetProperty("decisions").EnumerateArray().ToArray();
        Assert.Equal(new[] { earlier, latest, resultReview }, rows.Select(r => r.GetProperty("event").GetString()));
        Assert.Equal(new[] { false, true, true }, rows.Select(r => r.GetProperty("current").GetBoolean()));
        Assert.Equal(new[] { "signed", "self-attested", "signed" }, rows.Select(r => r.GetProperty("assurance").GetString()));
        Assert.Equal(new[] { "run", "run", resultId }, rows.Select(r => r.GetProperty("target").GetString()));
        Assert.All(rows, row => Assert.Equal(JsonValueKind.Null, row.GetProperty("state").ValueKind));
        Assert.Equal("2026-10-01T11:00:00.123456789Z", rows[0].GetProperty("at").GetString());
        Assert.Equal(1, detail.GetProperty("unsealedEvents").GetInt32());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ResultDetail_DisabledOrWithoutRoots_ReturnsNotConfigured(bool enabled, bool roots)
    {
        using var factory = Factory(enabled, roots); using var client = factory.CreateClient();
        using var json = await Read(client, "{ evidenceResultDetail(sourceId:\"none\",resultId:\"none\",at:\"bad\") { state code } }");
        Assert.Equal("NOT_CONFIGURED", json.RootElement.GetProperty("data").GetProperty("evidenceResultDetail").GetProperty("state").GetString());
        Assert.False(File.Exists(Database));
    }

    private static JsonObject IdentityJson(VerifiedSuiteEvidence evidence)
    {
        // Reuse the content-free domain report, not the GraphQL resolver or its transport mapper.
        var json = evidence.Identity.ToJson();
        json["contentDigest"] = json["suiteDigest"]?.DeepClone(); json.Remove("suiteDigest");
        json["sourceId"] = evidence.SourceId; json["indexInstanceId"] = evidence.IndexInstanceId;
        json["indexGeneration"] = evidence.IndexGeneration.ToString(CultureInfo.InvariantCulture);
        return json;
    }

    private static void AssertDetailParity(WebApplicationFactory<Query> factory, string source, string result, string at, JsonElement transported)
    {
        var direct = factory.Services.GetRequiredService<IResultDetailQueryService>().Result(source, result, AefTime.Parse(at));
        Assert.Equal(QueryState.Available, direct.State);
        var expected = JsonSerializer.SerializeToNode(direct.Data!.Result, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
        // This transport exposes result state and provenance. The evidence content queries cover the recorded payloads.
        expected.Remove("content");
        expected.Remove("omittedContentItems");
        expected.Remove("reasoning");
        expected.Remove("toolSequence");
        expected["sourceId"] = direct.Data.SourceId; expected["indexInstanceId"] = direct.Data.IndexInstanceId;
        expected["indexGeneration"] = direct.Data.IndexGeneration.ToString(CultureInfo.InvariantCulture);
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(transported.GetRawText())), "All sealed/effective detail and provenance must match the direct service.");
    }

    private string WriteDefinition(SqliteEvidenceIndexWriter index, string name, bool frozen, bool aborted, double threshold = 0.8, string? padding = null)
    {
        var manifest = new SuiteDefinitionReader().Read(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["schemaVersion"] = "1.0", ["kind"] = "composite", ["suiteRef"] = "bench:query",
            ["definitionVersion"] = "1", ["frozen"] = frozen,
            ["inputs"] = new JsonObject { ["rubric"] = SuiteDefinitionManifest.Hash("fixture"u8) },
            ["definition"] = new JsonObject { ["threshold"] = threshold }, ["caseIds"] = new JsonArray("case-a")
        }.ToJsonString()));
        var directory = Path.Combine(Root.Directory, name);
        var started = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero);
        var run = AefRunWriter.Create(directory, new AefRunHeader
        {
            RunId = name, Producer = new() { Name = "query-fixture", Version = "1" },
            Subject = new() { Ref = "agent:query", Kind = AefSubjectKind.Agent, Version = "1" },
            StartedAt = started, ContentCapture = AefContentCapture.Off,
            Execution = new() { TargetMode = AefTargetMode.Live, Stimulus = frozen ? AefStimulus.Suite : AefStimulus.Generated },
            Suite = new() { Ref = manifest.SuiteRef, Version = manifest.DefinitionVersion, Frozen = frozen, Digest = manifest.SuiteContentDigest },
            Ext = new JsonObject { ["agenteval.suiteIdentity"] = manifest.Metadata() }
        });
        run.SetMetrics([new() { Id = "quality", Kind = AefMetricKind.Score, Direction = AefMetricDirection.HigherBetter, Scale = AefScale.Between(0, 1) }]);
        run.PutExtFile(SuiteDefinitionManifest.ExtensionFile, manifest.ToBytes());
        if (!aborted) run.AddResult(new() { CaseId = "case-a", Path = "quality", Evaluator = new("code:quality"),
            State = AefState.Passed, Ext = padding is null ? null : new JsonObject { ["fixture.padding"] = padding }, Scores = [new() { Metric = "quality", Value = 0.9 }] });
        if (!aborted) run.SetSummary(new() { Lanes = [new AefSummaryLane("main", [new() { Metric = "quality", Path = "quality" }])] });
        run.Close(aborted ? AefRunStatus.Aborted : AefRunStatus.Completed, started.AddSeconds(1), aborted ? "cancelled" : null);
        AefSealer.Seal(directory);
        return index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read("root", name, directory)).SourceId;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
#endif

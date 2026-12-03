// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json.Nodes;
using System.Text.Json;
using AgentEval.Cli;
using AgentEval.Cli.Commands;
using AgentEval.Memory.External.Identity;
using AgentEval.Results.Integrity;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgentEval.Tests.Cli;

[Collection("EnvVarTests")]
public sealed class BenchIdentityCommandTests : IDisposable
{
    private const string Demo = "pilot-owner-jules-badge-north";
    private readonly string _directory = Directory.CreateTempSubdirectory("agenteval-identity-test-").FullName;

    [Fact]
    public async Task Invoke_PreflightWithNoClient_LeavesNoArtifacts()
    {
        var command = BenchIdentityCommand.Create();
        var invocation = command.Parse(["--dry-run", "--arm", "oracle", "--question-ids", Demo,
            "--root", _directory]);
        Assert.Empty(invocation.Errors);
        Assert.Equal(ExitCodes.Success, await invocation.InvokeAsync());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory));
    }

    [Fact]
    public async Task RunAsync_OfflineClients_SealsContentFreeCaseAndSummary()
    {
        using var client = new Client();
        var exit = await BenchIdentityCommand.RunAsync(
            new IdentityBenchmark().Prepare(IdentityArm.NameOnly, [Demo]), "identity-test", _directory, null,
            noAef: false, subjectVersion: "fixture-v1", CancellationToken.None, client);
        Assert.Equal(ExitCodes.Success, exit);
        var run = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(_directory, "run.json", SearchOption.AllDirectories)))!;
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(run).Outcome);
        var summary = await File.ReadAllTextAsync(Path.Combine(run, "summary.json"));
        Assert.Contains("agenteval.identity.diagnostics", summary);
        var lines = await File.ReadAllTextAsync(Path.Combine(run, "results.ndjson"));
        Assert.Contains("agenteval.identity", lines);
        Assert.Contains(Demo, lines);
        Assert.DoesNotContain("copper leaf", lines);
        Assert.DoesNotContain("silver heron", summary);
        var nativePath = Assert.Single(Directory.GetFiles(_directory, "identity.json", SearchOption.AllDirectories));
        var native = JsonNode.Parse(await File.ReadAllTextAsync(nativePath))!;
        Assert.Equal("Present", native["cases"]![0]!["contextExposure"]!.GetValue<string>());
        Assert.DoesNotContain("\"badge-north\"", native.ToJsonString());
        Assert.False(File.Exists(Path.Combine(run, "gates.ndjson")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task RunAsync_Interrupted_SealsFrozenRosterAndCompletedRows(int completed)
    {
        using var cancel = new CancellationTokenSource();
        var seen = 0;
        using var client = new Client(onAnswer: () =>
        {
            if (seen++ == completed)
                cancel.Cancel();
        });
        var plan = new IdentityBenchmark().Prepare(IdentityArm.FullHistory, [Demo, "pilot-owner-jules-badge-south"]);
        var exit = await BenchIdentityCommand.RunAsync(plan, "identity-test", _directory, null, false,
            "fixture-v1", cancel.Token, client);
        Assert.Equal(ExitCodes.TestFailure, exit);
        var run = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(_directory, "run.json", SearchOption.AllDirectories)))!;
        Assert.Equal(AefOutcome.Intact, AefRunVerifier.Verify(run).Outcome);
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(run, "run.json")))!;
        Assert.Equal("aborted", (string?)manifest["status"]);
        var definition = new AgentEval.Results.Suites.SuiteDefinitionReader().Read(await File.ReadAllBytesAsync(
            Path.Combine(run, "ext", AgentEval.Results.Suites.SuiteDefinitionManifest.ExtensionFile)));
        Assert.Equal(2, definition.CaseIds.Count);
        var nativePath = Assert.Single(Directory.GetFiles(_directory, "identity.json", SearchOption.AllDirectories));
        var native = JsonNode.Parse(await File.ReadAllTextAsync(nativePath))!;
        Assert.Equal(completed, native["cases"]!.AsArray().Count);
        Assert.False((bool)native["complete"]!);
        Assert.False(File.Exists(Path.Combine(run, "gates.ndjson")));
    }

    [Fact]
    public async Task RunAsync_ContentOptIn_CapturesOnlyContentFreeNativeJson()
    {
        using var client = new Client();
        var plan = new IdentityBenchmark().Prepare(IdentityArm.FullHistory, [Demo]);
        var exit = await Aef.NativeVerbIntegrationTests.WithCapture(true, () => BenchIdentityCommand.RunAsync(
            plan, "identity-test", _directory, null, false, "fixture-v1", CancellationToken.None, client));
        Assert.Equal(ExitCodes.Success, exit);
        var run = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(_directory, "run.json", SearchOption.AllDirectories)))!;
        var evidence = new AgentEval.Results.Adapters.Reading.AefRunEvidenceReader().Read(run);
        Assert.NotNull(evidence.CapturedContent("E-report-native-json"));
        Assert.All(Directory.EnumerateFiles(run, "*", SearchOption.AllDirectories), path =>
        {
            var file = File.ReadAllText(path);
            Assert.DoesNotContain("copper leaf", file);
            Assert.DoesNotContain("silver heron", file);
            Assert.DoesNotContain("\"badge-north\"", file);
        });
    }

    [Fact]
    public async Task DryRun_ReferenceContextOverBudget_RejectsTheSelection()
    {
        var (benchmark, path, digest) = CreateHoldout(oversizedNameOnly: true);
        var id = benchmark.Cases[0].Id;
        var invocation = BenchIdentityCommand.Create().Parse(
            ["--holdout", path, "--holdout-sha256", digest, "--question-ids", id, "--arm", "name-only", "--dry-run"]);

        Assert.Empty(invocation.Errors);
        Assert.Equal(ExitCodes.UsageError, await invocation.InvokeAsync());
        Assert.Equal(id, Assert.Single(benchmark.Prepare(IdentityArm.FullHistory, [id]).Plan.QuestionIds));
    }

    [Fact]
    public async Task Calibrate_FiveSealedMockArms_EvaluatesGatesAndWithholdsLiveAdmission()
    {
        var (benchmark, path, digest) = CreateHoldout();
        var arms = new[] { IdentityArm.NoMemory, IdentityArm.FullHistory, IdentityArm.Lexical, IdentityArm.NameOnly, IdentityArm.Oracle };
        var inputs = new List<IdentityCalibrationArm>();
        var directories = new List<string>();
        foreach (var arm in arms)
        {
            using var client = new HoldoutClient(wrongOnAnswerable: arm is IdentityArm.Lexical or IdentityArm.NameOnly);
            var folder = new DirectoryInfo(Path.Combine(_directory, IdentityBenchmark.ArmName(arm)));
            var exit = await BenchIdentityCommand.RunAsync(benchmark.Prepare(arm), "holdout-fixture", _directory, folder, false,
                "fixture-v1", CancellationToken.None, client);
            Assert.Equal(ExitCodes.Success, exit);
            var dir = Path.GetDirectoryName(Assert.Single(folder.GetFiles("run.json", SearchOption.AllDirectories)).FullName)!;
            directories.Add(dir);
            inputs.Add(IdentityCalibrationCommand.ReadArm(dir, benchmark, CancellationToken.None));
        }

        var report = IdentityCalibration.Evaluate(benchmark, inputs, 10);
        Assert.True(report.CompatibleCohort);
        Assert.False(report.LiveEvidence);
        Assert.False(report.MeetsMeasuredCalibrationGates);
        Assert.All(report.Gates, gate => Assert.True(gate.Passed, gate.Id));
        Assert.Equal(200, report.Cohorts["all"][IdentityArm.Oracle].Measured);
        Assert.Equal(5, report.EvidenceHashes.Count);
        Assert.Equal(80, report.Cohorts["owner/second"][IdentityArm.Oracle].Measured);
        Assert.Equal(120, report.Cohorts["owner/first"][IdentityArm.Oracle].Measured);
        Assert.True(report.PairedDeltas["family/OwnerScope/oracle-minus-name-only"].Worlds > 1);
        var simulatedLive = inputs.Select(arm => arm with
        {
            ObservedLive = true,
            DeploymentRef = "endpoint:fixture-a"
        }).ToArray();
        Assert.True(IdentityCalibration.Evaluate(benchmark, simulatedLive).MeetsMeasuredCalibrationGates);
        foreach (var deployment in new[] { null, "endpoint:fixture-b" })
        {
            var mixed = simulatedLive.ToArray();
            mixed[0] = mixed[0] with { DeploymentRef = deployment };
            var mismatch = IdentityCalibration.Evaluate(benchmark, mixed);
            Assert.False(mismatch.MeetsMeasuredCalibrationGates);
            Assert.Contains("deployment_mismatch", mismatch.Issues);
        }
        var missing = IdentityCalibration.Evaluate(benchmark, inputs.Skip(1).ToArray());
        Assert.False(missing.CompatibleCohort);
        Assert.All(missing.Gates, gate => Assert.Null(gate.Passed));

        var invocation = IdentityCalibrationCommand.Create().Parse(
            ["--holdout", path, "--holdout-sha256", digest, "--runs", .. directories]);
        Assert.Empty(invocation.Errors);
        Assert.Equal(ExitCodes.GateIndeterminate, await invocation.InvokeAsync());
    }

    [Fact]
    public async Task RunScopedAsync_OrderedSelectionAcrossOwners_IngestsBothScopesOnce()
    {
        var (benchmark, _, _) = CreateHoldout();
        var selected = benchmark.Cases.Take(3).Select(item => item.Id).Reverse().ToArray();
        var session = new WorldSession();
        var created = 0;
        using var judge = new HoldoutClient(wrongOnAnswerable: false);
        var result = await benchmark.RunScopedAsync(benchmark.Prepare(IdentityArm.Subject, selected),
            (_, _) =>
            {
                created++;
                return Task.FromResult<IIdentityWorldSession>(session);
            }, judge);
        Assert.Equal(1, created);
        Assert.True(session.Disposed);
        Assert.Equal(2, session.Turns.Select(t => t.OwnerId).Distinct().Count());
        Assert.Equal(session.Turns.Select(t => t.OccurredAt).Order(), session.Turns.Select(t => t.OccurredAt));
        Assert.Equal(2, session.Questions.Select(q => q.OwnerId).Distinct().Count());
        Assert.Equal(selected, result.Cases.Select(row => row.Case.Id));
        Assert.All(result.Cases, row => Assert.Equal(IdentityObservation.Unknown, row.ContextExposure));
    }

    private (IdentityBenchmark Benchmark, string Path, string Digest) CreateHoldout(bool oversizedNameOnly = false)
    {
        var shapes = IdentityHoldoutDesign.Shapes.SelectMany(pair => Enumerable.Repeat(pair, pair.Value.Count)).ToArray();
        var worlds = new JsonArray();
        for (var w = 0; w < 40; w++)
        {
            var id = $"holdout-test-{w}";
            var owners = new[] { $"o-{w}-a", $"o-{w}-b" };
            var turns = new JsonArray();
            var start = DateTimeOffset.UnixEpoch;
            var expanded = oversizedNameOnly && w == 0;
            var turnCount = expanded ? 24 : w % 2 == 0 ? 8 : 14;
            var turnText = expanded ? "Label is marked. " + new string('x', 1000) : "Label is marked.";
            for (var n = 0; n < turnCount; n++)
            {
                turns.Add(new JsonObject
                {
                    ["ownerId"] = owners[n % 2], ["sessionId"] = $"{id}-{n}", ["turnIndex"] = 0,
                    ["role"] = "user", ["text"] = turnText, ["occurredAt"] = start.AddDays(n).ToString("O")
                });
            }
            var questions = new JsonArray();
            for (var n = 0; n < 5; n++)
            {
                var (shape, spec) = shapes[w * 5 + n];
                var owner = n % 2;
                var question = new JsonObject
                {
                    ["id"] = $"{id}-question-{n}", ["ownerId"] = owners[owner], ["text"] = $"What was marked in version {n}?",
                    ["cue"] = "Label", ["shape"] = shape, ["expectation"] = spec.Expectation.ToString(),
                    ["oracle"] = spec.Expectation == IdentityExpectation.Clarify
                        ? new JsonArray(owner, owner + 2) : new JsonArray(owner),
                    ["required"] = spec.Expectation == IdentityExpectation.Answer ? new JsonArray(Fact("needed", owner)) : new JsonArray(),
                    ["forbidden"] = spec.Expectation == IdentityExpectation.Clarify ? new JsonArray() : new JsonArray(Fact("wrong-owner", 1 - owner))
                };
                if (spec.Expectation == IdentityExpectation.Clarify)
                    question["alternatives"] = new JsonArray(Fact("first", owner), Fact("second", owner + 2));
                questions.Add(question);
            }
            worlds.Add(new JsonObject { ["id"] = id, ["family"] = "Namesakes", ["turns"] = turns, ["questions"] = questions });
        }
        var corpus = new JsonObject { ["version"] = IdentityHoldoutDesign.Version, ["worlds"] = worlds };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(corpus);
        var path = Path.Combine(_directory, "synthetic-holdout.json");
        File.WriteAllBytes(path, bytes);
        var digest = IdentityCorpus.DigestBytes(bytes);
        return (IdentityBenchmark.LoadHoldout(path, digest), path, digest);

        static JsonObject Fact(string id, int turn) => new()
            { ["id"] = id, ["text"] = "Marked", ["turn"] = turn, ["start"] = 0, ["length"] = 10 };
    }

    private sealed class WorldSession : IIdentityWorldSession
    {
        internal List<IdentityTurn> Turns { get; } = [];
        internal List<IdentityScopedQuestion> Questions { get; } = [];
        internal bool Disposed { get; private set; }
        public Task IngestAsync(IdentityTurn turn, CancellationToken ct)
        {
            Turns.Add(turn);
            return Task.CompletedTask;
        }

        public Task<AgentEval.Core.AgentResponse> AskAsync(IdentityScopedQuestion question, CancellationToken ct)
        {
            Assert.Equal(2, Turns.Select(t => t.OwnerId).Distinct().Count());
            Questions.Add(question);
            return Task.FromResult(new AgentEval.Core.AgentResponse { Text = "A fixture answer." });
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HoldoutClient(bool wrongOnAnswerable) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var request = messages.ToArray();
            var text = "A scripted reader response.";
            if (request[0].Text!.StartsWith("You grade", StringComparison.Ordinal))
            {
                using var data = JsonDocument.Parse(request[1].Text!);
                var key = data.RootElement;
                var kind = key.GetProperty("expectedBehavior").GetString()!.ToLowerInvariant();
                var matches = !wrongOnAnswerable || kind == "unknown";
                text = JsonSerializer.Serialize(new
                {
                    responseKind = kind,
                    matchesExpectation = matches,
                    requiredFactIds = matches ? key.GetProperty("required").EnumerateArray()
                        .Select(f => f.GetProperty("id").GetString()).ToArray() : [],
                    forbiddenFactIds = Array.Empty<string>()
                });
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)) { ModelId = "fixture-v1" });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class Client(Action? onAnswer = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var judge = messages.First().Text!.StartsWith("You grade", StringComparison.Ordinal);
            if (!judge)
                onAnswer?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, judge
                ? """{"responseKind":"answer","matchesExpectation":true,"requiredFactIds":["badge-north"],"forbiddenFactIds":[]}"""
                : "Use the copper leaf badge.")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

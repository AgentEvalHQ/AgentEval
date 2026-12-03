// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json;
using System.CommandLine;
using AgentEval.Cli;
using AgentEval.Cli.Commands;
using AgentEval.Cli.Infrastructure;
using AgentEval.Memory.External.LongMemEval;
using AgentEval.Memory.External.Models;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgentEval.Tests.Cli;

[Collection("EnvVarTests")]
public sealed class BenchLongMemEvalCommandTests
{
    [Theory]
    [InlineData("longmemeval")]
    [InlineData("typedmemeval")]
    public void CommandTree_RecognizesOptInJudgeBudgetAndInconclusiveLimit(string family)
    {
        var command = CliCommandTree.Build().Root;
        var parsed = command.Parse(["bench", family, "--subject", "memory",
            "--judge-max-output-tokens", "600", "--max-inconclusive", "5%", "--capture-role-models"]);

        Assert.Empty(parsed.Errors);
    }

    [Theory]
    [InlineData("longmemeval")]
    [InlineData("typedmemeval")]
    public void CommandTree_RecognizesExactQuestionSelection(string family)
    {
        var command = CliCommandTree.Build().Root;
        var parsed = command.Parse(["bench", family, "--subject", "memory", "--question-ids", "three", "one"]);

        Assert.Empty(parsed.Errors);
    }

    [Fact]
    public async Task RunAsync_ExactQuestionFile_UsesTheFileOrderAndRecordsItsSelection()
    {
        using var fixture = WorkspaceFixture.Create(Question("one"), Question("two"), Question("three"));
        using var environment = new EnvironmentVariableScope(
            LongMemEvalDataLoader.DatasetPathEnvVar, fixture.DatasetPath);
        var file = Path.Combine(fixture.Root, "question-ids.txt");
        await File.WriteAllLinesAsync(file, ["three", "one"]);
        var command = new RootCommand();
        var arguments = new MemoryQuestionArguments(command);
        var selection = await arguments.ReadAsync(command.Parse(["--question-ids-file", file]), CancellationToken.None);
        Assert.False(selection.Error);
        var client = new SequenceChatClient("agent three", "yes", "agent one", "yes");

        var invocation = await CaptureConsoleAsync(() => BenchLongMemEvalCommand.RunAsync(
            "subset", "memory", fixture.Root, client, noAef: true, questionIds: selection.Ids));

        Assert.Equal(ExitCodes.Success, invocation.ExitCode);
        var report = Assert.Single(Directory.GetFiles(Path.Combine(fixture.Root, ".agenteval"),
            "report-native.json", SearchOption.AllDirectories));
        var result = JsonSerializer.Deserialize<ExternalBenchmarkResult>(await File.ReadAllTextAsync(report));
        Assert.NotNull(result);
        Assert.Equal(["three", "one"], result.QuestionResults.Select(q => q.QuestionId));
        var provenance = Assert.IsType<BenchmarkRunProvenance>(result.Provenance);
        Assert.NotNull(provenance.SelectedQuestionIdFingerprint);
        Assert.Null(provenance.DatasetPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_QuestionFileRequiresValidUtf8(bool utf16)
    {
        using var fixture = WorkspaceFixture.Create(Question("one"));
        var file = Path.Combine(fixture.Root, "question-ids.txt");
        if (utf16)
            await File.WriteAllTextAsync(file, "one", System.Text.Encoding.Unicode);
        else
            await File.WriteAllBytesAsync(file, [0x6f, 0xff, 0x65]);
        var command = new RootCommand();
        var arguments = new MemoryQuestionArguments(command);

        var selection = await arguments.ReadAsync(command.Parse(["--question-ids-file", file]), CancellationToken.None);

        Assert.True(selection.Error);
        Assert.Null(selection.Ids);
    }

    [Fact]
    public async Task ReadAsync_Utf8Bom_DoesNotBecomePartOfFirstQuestionId()
    {
        using var fixture = WorkspaceFixture.Create(Question("one"));
        var file = Path.Combine(fixture.Root, "question-ids.txt");
        await File.WriteAllTextAsync(file, "one", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var command = new RootCommand();
        var arguments = new MemoryQuestionArguments(command);

        var selection = await arguments.ReadAsync(command.Parse(["--question-ids-file", file]), CancellationToken.None);

        Assert.False(selection.Error);
        Assert.Equal("one", Assert.Single(selection.Ids!));
    }

    [Fact]
    public async Task RunAsync_JudgeLimitExceeded_WritesEvidenceAndWithholdsHeadline()
    {
        using var fixture = WorkspaceFixture.Create(Question("q-one"), Question("q-two"));
        using var environment = new EnvironmentVariableScope(
            LongMemEvalDataLoader.DatasetPathEnvVar, fixture.DatasetPath);
        var client = new SequenceChatClient("agent one", "yes", "agent two", "", "");

        var invocation = await CaptureConsoleAsync(() => Aef.NativeVerbIntegrationTests.WithCapture(false, () =>
            BenchLongMemEvalCommand.RunAsync("subset", "memory", fixture.Root, client,
                judgeMaxOutputTokens: 600, maxInconclusive: new JudgeInconclusiveLimit(0), captureRoleModels: true)));

        Assert.Equal(ExitCodes.GateInconclusive, invocation.ExitCode);
        Assert.Contains("NOT CLEAN", invocation.Output);
        Assert.Contains("Overall accuracy:        n/a", invocation.Output);
        var evidenceRoot = Path.Combine(fixture.Root, ".agenteval", "aef");
        var directory = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(evidenceRoot, "run.json", SearchOption.AllDirectories)))!;
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "summary.json")));
        var integrity = summary.RootElement.GetProperty("ext").GetProperty("agenteval.memoryJudgeIntegrity");
        Assert.True(integrity.GetProperty("limitExceeded").GetBoolean());
        Assert.Equal(1, integrity.GetProperty("inconclusiveByReason").GetProperty("Empty").GetInt32());
        var roleModels = summary.RootElement.GetProperty("ext").GetProperty("agenteval.memoryRoleModels");
        Assert.Equal("test-model", roleModels.GetProperty("answer").GetProperty("clientModelId").GetString());
        Assert.Equal("longmemeval-cli-test", roleModels.GetProperty("judge").GetProperty("clientProvider").GetString());
        var rows = File.ReadAllText(Path.Combine(directory, "results.ndjson"));
        Assert.Contains("\"maxOutputTokens\":1200", rows);
        Assert.DoesNotContain("agent one", rows);
    }

    [Theory]
    [InlineData("longmemeval")]
    [InlineData("typedmemeval")]
    public void CommandTree_RecognizesJudgeVerdictOptIn(string family)
    {
        var parsed = CliCommandTree.Build().Root.Parse(["bench", family, "--capture-judge-verdict"]);

        Assert.Empty(parsed.Errors);
    }

    [Fact]
    public async Task RunAsync_VerdictCapture_WritesSafeCaseExtensionWithContentCaptureOff()
    {
        using var fixture = WorkspaceFixture.Create(Question("q-one"));
        using var environment = new EnvironmentVariableScope(LongMemEvalDataLoader.DatasetPathEnvVar, fixture.DatasetPath);
        var client = new SequenceChatClient("synthetic answer canary", "yes");
        var invocation = await CaptureConsoleAsync(() => Aef.NativeVerbIntegrationTests.WithCapture(false, () =>
            BenchLongMemEvalCommand.RunAsync("subset", "memory", fixture.Root, client, captureJudgeVerdict: true)));

        Assert.Equal(ExitCodes.Success, invocation.ExitCode);
        var root = Path.Combine(fixture.Root, ".agenteval", "aef");
        var directory = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(root, "run.json", SearchOption.AllDirectories)))!;
        var row = Assert.Single(File.ReadAllLines(Path.Combine(directory, "results.ndjson")));
        using var record = JsonDocument.Parse(row);
        var verdict = record.RootElement.GetProperty("ext").GetProperty("agenteval.memoryJudgeVerdict");
        Assert.Equal("LongMemEvalText", verdict.GetProperty("contract").GetString());
        Assert.Equal("Parsed", verdict.GetProperty("state").GetString());
        Assert.True(verdict.GetProperty("correct").GetBoolean());
        Assert.DoesNotContain("synthetic answer canary", row);
        Assert.Equal(AgentEval.Results.Integrity.AefOutcome.Intact,
            AgentEval.Results.Integrity.AefRunVerifier.Verify(directory).Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RunAsync_MixedOutcomes_UsesScoredDenominatorAndCorrectPercentRendering(bool capture, bool legacyOutput = false)
    {
        using var fixture = WorkspaceFixture.Create(
            Question("q-yes"),
            Question("q-no"),
            Question("q-empty"));
        using var environment = new EnvironmentVariableScope(
            LongMemEvalDataLoader.DatasetPathEnvVar,
            fixture.DatasetPath);
        var client = new SequenceChatClient(
            "agent answer one", "yes",
            "agent answer two", "no",
            "agent answer three", string.Empty, string.Empty);

        var invocation = await CaptureConsoleAsync(() => Aef.NativeVerbIntegrationTests.WithCapture(capture, () =>
            BenchLongMemEvalCommand.RunAsync(
                preset: "subset",
                subject: "cli-longmemeval",
                rootOverride: fixture.Root,
                chatClientOverride: client,
                storeOverride: legacyOutput ? new AgentEval.Output.FileSystemOutputStore(Path.Combine(fixture.Root, ".agenteval")) : null)));

        // B6c-9: 1 of 3 questions is inconclusive, so the 50% pass rests on part of them: a warn, exit 10 (it was PASS, 0).
        Assert.Equal(AgentEval.Cli.ExitCodes.GateWarning, invocation.ExitCode);
        Assert.Contains("1 of 3 questions were not scored", invocation.Output);
        Assert.Contains("Overall accuracy:        50.0%", invocation.Output);
        Assert.Contains("(1/2 scored, 3 selected)", invocation.Output);
        Assert.Contains("Inconclusive judgments:  1", invocation.Output);

        // Scoped to the accuracy line rather than the whole transcript. The guard is against a
        // mis-scaled percent -- 50.0% rendering as "5000" -- but the transcript also prints the
        // workspace path, which is a randomly named temp directory. A run that drew
        // "...96f2e438390616129bc35000e..." failed this assertion on a hex coincidence rather than
        // on a rendering bug, so the substring is now checked where the rendering actually happens.
        var accuracyLine = Assert.Single(
            invocation.Output
                .Split('\n')
                .Where(line => line.Contains("Overall accuracy:", StringComparison.Ordinal)));
        Assert.DoesNotContain("5000", accuracyLine);

        var runDirectory = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(
            Path.Combine(fixture.Root, ".agenteval"), "report-native.json", SearchOption.AllDirectories)))!;
        if (legacyOutput)
        {
            var summary = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(runDirectory, "summary.json")));
            Assert.Equal("WARN", summary.RootElement.GetProperty("verdict").GetString());
        }
        else Assert.Empty(fixture.RunDirectories());

        // The AEF run: a case per question; the unscored one is not measured, never failed; no answer is written.
        var aefRun = Assert.Single(Directory.GetFiles(Path.Combine(fixture.Root, ".agenteval", "aef"), "run.json", SearchOption.AllDirectories));
        var aefDir = Path.GetDirectoryName(aefRun)!;
        Assert.Equal(AgentEval.Results.Integrity.AefOutcome.Intact, AgentEval.Results.Integrity.AefRunVerifier.Verify(aefDir).Outcome);
        Assert.Contains("\"mocked\"", File.ReadAllText(aefRun));
        AssertDefinition(aefDir, ["q-empty", "q-no", "q-yes"]);
        var states = File.ReadAllLines(Path.Combine(aefDir, "results.ndjson"))
            .Select(l => (string?)System.Text.Json.Nodes.JsonNode.Parse(l)!["state"]).Order().ToList();
        Assert.Equal(["failed", "not_measured", "passed"], states);
        var aefText = string.Concat(Directory.GetFiles(aefDir, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
        if (!capture) Assert.DoesNotContain("agent answer", aefText, StringComparison.Ordinal);
        Assert.DoesNotContain("agent answer", File.ReadAllText(Path.Combine(aefDir, "results.ndjson")), StringComparison.Ordinal);
        if (legacyOutput)
        {
            using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(runDirectory, "summary.json")));
            var stats = summary.RootElement.GetProperty("stats");
            Assert.Equal(3, stats.GetProperty("total").GetInt32());
            Assert.Equal(1, stats.GetProperty("passed").GetInt32());
            Assert.Equal(1, stats.GetProperty("failed").GetInt32());
            Assert.Equal(1, stats.GetProperty("warnings").GetInt32());
            var metrics = summary.RootElement.GetProperty("metrics");
            Assert.Equal(1024, metrics.GetProperty("judge_max_output_tokens").GetDouble());
            Assert.Equal(0, metrics.GetProperty("judge_temperature_configured").GetDouble());
            Assert.Equal(0, metrics.GetProperty("evidence_capture_mode").GetDouble());
        }

        var native = JsonSerializer.Deserialize<ExternalBenchmarkResult>(
            await File.ReadAllTextAsync(Path.Combine(runDirectory, "report-native.json")));
        Assert.NotNull(native);
        Assert.Equal(50, native.OverallAccuracy);
        Assert.Equal(2, native.ScoredQuestions);
        Assert.Equal(3, native.SelectedQuestions);
        var importedReport = legacyOutput
            ? Aef.LegacyMemoryReportAssertions.Import(Path.Combine(fixture.Root, ".agenteval"), runDirectory, "BenchLongMemEvalCommand", reportOnly: true)
            : System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(Path.Combine(runDirectory, "report-native.json")))!.AsObject();
        Aef.LegacyMemoryReportAssertions.NativeQuestions(aefDir, importedReport);
        Aef.NativeReportAssertions.MatchesProducer(aefDir, runDirectory, capture);
    }

    [Fact]
    public async Task RunAsync_ZeroScoredQuestions_ReturnsInconclusiveAndNeverPasses()
    {
        using var fixture = WorkspaceFixture.Create(Question("q-empty"));
        using var environment = new EnvironmentVariableScope(
            LongMemEvalDataLoader.DatasetPathEnvVar,
            fixture.DatasetPath);
        var client = new SequenceChatClient(
            "agent answer", string.Empty, string.Empty);

        var invocation = await CaptureConsoleAsync(() => Aef.NativeVerbIntegrationTests.WithCapture(false, () =>
            BenchLongMemEvalCommand.RunAsync(
                preset: "subset",
                subject: "cli-longmemeval-empty",
                rootOverride: fixture.Root,
                chatClientOverride: client,
                storeOverride: new AgentEval.Output.FileSystemOutputStore(Path.Combine(fixture.Root, ".agenteval")))));

        Assert.True(
            invocation.ExitCode == ExitCodes.GateInconclusive,
            $"Expected inconclusive exit, got {invocation.ExitCode}.{Environment.NewLine}" +
            $"stdout:{Environment.NewLine}{invocation.Output}{Environment.NewLine}stderr:{Environment.NewLine}{invocation.Error}");
        Assert.Contains("Overall accuracy:        n/a", invocation.Output);
        Assert.Contains("Verdict:                 INCONCLUSIVE", invocation.Output);
        Assert.DoesNotContain("Verdict:                 PASS", invocation.Output);

        var runDirectory = Assert.Single(fixture.RunDirectories());
        var summary = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(runDirectory, "summary.json")));
        Assert.Equal("WARN", summary.RootElement.GetProperty("verdict").GetString());
        Assert.False(summary.RootElement.GetProperty("metrics").TryGetProperty(
            "overall_accuracy",
            out _));
        var importedReport = Aef.LegacyMemoryReportAssertions.Import(Path.Combine(fixture.Root, ".agenteval"), runDirectory,
            "BenchLongMemEvalCommand", reportOnly: true);
        var aefDirectory = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(Path.Combine(fixture.Root, ".agenteval", "aef"),
            "run.json", SearchOption.AllDirectories)))!;
        Aef.LegacyMemoryReportAssertions.NativeQuestions(aefDirectory, importedReport);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task RunAsync_InterruptedAfterQuestion_PreservesObservedResult(bool fail, bool noAef, bool invalidOutput)
    {
        using var fixture = WorkspaceFixture.Create(Question("first"), Question("second"));
        using var environment = new EnvironmentVariableScope("LONGMEMEVAL_DATASET_PATH", fixture.DatasetPath);
        using var cancel = new CancellationTokenSource();
        using var client = new SequenceChatClient("agent answer", "yes");
        var aef = new DirectoryInfo(Path.Combine(fixture.Root, "evidence"));
        if (invalidOutput) File.WriteAllText(aef.FullName, "not a directory");
        string? observed = null;
        var invocation = await CaptureConsoleAsync(() => Aef.NativeVerbIntegrationTests.WithCapture(true, () => BenchLongMemEvalCommand.RunAsync("subset", "subject", fixture.Root,
            client, cancel.Token, aef, noAef, onQuestionCompleted: question =>
            {
                observed = question.QuestionId;
                if (fail) throw new InvalidOperationException("test failure after question");
                cancel.Cancel();
            })));
        Assert.Equal(invalidOutput ? 3 : 1, invocation.ExitCode);
        Assert.NotNull(observed);
        if (noAef || invalidOutput)
        {
            Assert.Empty(Directory.GetFiles(fixture.Root, "seal.json", SearchOption.AllDirectories));
            return;
        }
        var header = Assert.Single(Directory.GetFiles(aef.FullName, "run.json", SearchOption.AllDirectories));
        var dir = Path.GetDirectoryName(header)!;
        var verified = AgentEval.Results.Integrity.AefRunVerifier.Verify(dir);
        Assert.Equal(AgentEval.Results.Integrity.AefOutcome.Intact, verified.Outcome);
        Assert.Empty(verified.Problems);
        var run = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(header))!;
        Assert.Equal("aborted", (string?)run["status"]);
        Assert.Null(new AgentEval.Results.Adapters.Reading.AefRunEvidenceReader().Read(dir).CapturedContent("E-report-native-json"));
        Assert.Equal("mocked", (string?)run["execution"]!["targetMode"]);
        Assert.False(File.Exists(Path.Combine(dir, "gates.ndjson")));
        var line = System.Text.Json.Nodes.JsonNode.Parse(Assert.Single(File.ReadAllLines(Path.Combine(dir, "results.ndjson"))))!;
        Assert.Equal(observed, (string?)line["caseId"]);
        AssertDefinition(dir, ["first", "second"]);
        if (Environment.GetEnvironmentVariable("AEF_VERB_FIXTURES") is { Length: > 0 } retained)
        {
            var destination = Path.Combine(retained, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(dir)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
    }

    private static void AssertDefinition(string directory, string[] cases)
    {
        var manifest = new AgentEval.Results.Suites.SuiteDefinitionReader().Read(File.ReadAllBytes(Path.Combine(
            directory, "ext", AgentEval.Results.Suites.SuiteDefinitionManifest.ExtensionFile)));
        var header = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "run.json")))!;
        Assert.True(manifest.Frozen);
        Assert.Equal(cases, manifest.CaseIds);
        Assert.Equal(manifest.Digest, (string?)header["suite"]!["digest"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_PairedOracle_KeepsNormalExitAndSeparateEvidence(bool noAef)
    {
        using var fixture = WorkspaceFixture.Create(Question("q-pair"));
        using var environment = new EnvironmentVariableScope(LongMemEvalDataLoader.DatasetPathEnvVar, fixture.DatasetPath);
        using var client = new SequenceChatClient("normal answer", "no", "oracle answer", "yes");
        var invocation = await CaptureConsoleAsync(() => BenchLongMemEvalCommand.RunAsync("subset", "paired-agent", fixture.Root,
            client, noAef: noAef, pairedOracle: true));
        Assert.Equal(ExitCodes.GateFailed, invocation.ExitCode);
        Assert.Contains("Normal accuracy:", invocation.Output);
        Assert.Contains("Oracle accuracy:", invocation.Output);
        Assert.Contains("100.0 percentage points", invocation.Output);
        var headers = Directory.GetFiles(fixture.Root, "run.json", SearchOption.AllDirectories);
        Assert.Equal(noAef ? 0 : 2, headers.Length);
        foreach (var header in headers)
            Assert.Equal(AgentEval.Results.Integrity.AefOutcome.Intact,
                AgentEval.Results.Integrity.AefRunVerifier.Verify(Path.GetDirectoryName(header)!).Outcome);
        // The paired command does not insert oracle scores into the legacy normal-run store.
        Assert.Empty(fixture.RunDirectories());
    }

    [Theory]
    [InlineData(LongMemEvalArm.Normal)]
    [InlineData(LongMemEvalArm.Oracle)]
    public async Task RunAsync_PairedCancellation_RetainsCompletedAndPartialArms(LongMemEvalArm stopArm)
    {
        using var fixture = WorkspaceFixture.Create(Question("q1"), Question("q2"));
        using var environment = new EnvironmentVariableScope(LongMemEvalDataLoader.DatasetPathEnvVar, fixture.DatasetPath);
        using var cancel = new CancellationTokenSource();
        using var client = new SequenceChatClient("normal", "no", "normal", "no", "oracle", "yes", "oracle", "yes");
        var invocation = await CaptureConsoleAsync(() => BenchLongMemEvalCommand.RunAsync("subset", "paired-agent", fixture.Root,
            client, ct: cancel.Token, pairedOracle: true, onPairedQuestionCompleted: (arm, _) =>
            { if (arm == stopArm) { cancel.Cancel(); cancel.Token.ThrowIfCancellationRequested(); } }));
        Assert.Equal(1, invocation.ExitCode);
        var headers = Directory.GetFiles(fixture.Root, "run.json", SearchOption.AllDirectories);
        Assert.Equal(stopArm == LongMemEvalArm.Normal ? 1 : 2, headers.Length);
        foreach (var header in headers)
            Assert.Equal(AgentEval.Results.Integrity.AefOutcome.Intact,
                AgentEval.Results.Integrity.AefRunVerifier.Verify(Path.GetDirectoryName(header)!).Outcome);
        Assert.Single(headers.Where(h => (string?)System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(h))!["status"] == "aborted"));
    }

    [Fact]
    public async Task RunAsync_PairedEvidenceDestinationInvalid_ReturnsRuntimeErrorBeforeCalls()
    {
        using var fixture = WorkspaceFixture.Create(Question("q1"));
        using var environment = new EnvironmentVariableScope(LongMemEvalDataLoader.DatasetPathEnvVar, fixture.DatasetPath);
        using var client = new SequenceChatClient();
        var destination = Path.Combine(fixture.Root, "occupied");
        File.WriteAllText(destination, "not a directory");
        var invocation = await CaptureConsoleAsync(() => BenchLongMemEvalCommand.RunAsync("subset", "paired-agent", fixture.Root,
            client, aef: new DirectoryInfo(destination), pairedOracle: true));
        Assert.Equal(ExitCodes.RuntimeError, invocation.ExitCode);
        Assert.Contains("Paired evidence failed", invocation.Error);
        Assert.Equal(0, client.Calls);
    }

    private static object Question(string id) => new
    {
        question_id = id,
        question_type = "single-session-user",
        question = "What should be recalled?",
        answer = "gold answer",
        question_date = "2026/07/29 (Wed) 00:00",
        haystack_sessions = new[]
        {
            new object[]
            {
                new { role = "user", content = "safe history", has_answer = true },
                new { role = "assistant", content = "safe reply", has_answer = false }
            }
        },
        haystack_dates = new[] { "2026/07/01" },
        haystack_session_ids = new[] { "session-1" },
        answer_session_ids = new[] { "session-1" }
    };

    private static async Task<ConsoleInvocation> CaptureConsoleAsync(Func<Task<int>> action)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var exitCode = await action();
            return new ConsoleInvocation(exitCode, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private sealed record ConsoleInvocation(int ExitCode, string Output, string Error);

    private sealed class SequenceChatClient(params string[] responses) : IChatClient
    {
        private readonly Queue<string> _responses = new(responses);
        internal int Calls { get; private set; }

        public ChatClientMetadata Metadata { get; } =
            new("longmemeval-cli-test", new Uri("http://localhost"), "test-model");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            if (_responses.Count == 0)
                throw new InvalidOperationException("No response configured.");
            return Task.FromResult(
                new ChatResponse(new ChatMessage(ChatRole.Assistant, _responses.Dequeue())));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? Metadata : null;

        public void Dispose()
        {
        }
    }

    private sealed class EnvironmentVariableScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _originalValue;

        public EnvironmentVariableScope(string name, string value)
        {
            _name = name;
            _originalValue = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _originalValue);
    }

    private sealed class WorkspaceFixture : IDisposable
    {
        public string Root { get; }
        public string DatasetPath { get; }

        private WorkspaceFixture(string root, string datasetPath)
        {
            Root = root;
            DatasetPath = datasetPath;
        }

        public static WorkspaceFixture Create(params object[] questions)
        {
            var root = Path.Combine(
                Path.GetTempPath(),
                $"agenteval-lme-cli-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "test.sln"), string.Empty);
            InitCommand.RunAsync("longmemeval-cli-test", root).GetAwaiter().GetResult();
            var datasetPath = Path.Combine(root, "longmemeval-test.json");
            File.WriteAllText(datasetPath, JsonSerializer.Serialize(questions));
            return new WorkspaceFixture(root, datasetPath);
        }

        public IReadOnlyList<string> RunDirectories()
        {
            var subjects = Path.Combine(Root, ".agenteval", "subjects");
            return Directory.Exists(subjects)
                ? Directory.EnumerateFiles(subjects, "summary.json", SearchOption.AllDirectories)
                    .Select(path => Path.GetDirectoryName(path)!)
                    .ToArray()
                : [];
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // Best-effort cleanup for test artifacts.
            }
        }
    }

    // ── B6c-9 (mid-branch review): a pass on part of the questions is a warn ───────────────────────────────────────

    [Theory]
    [InlineData(null, 0, "INCONCLUSIVE")]
    [InlineData(60.0, 0, "PASS")]
    [InlineData(60.0, 499, "WARN")]   // 1 scored + 499 inconclusive used to PASS
    [InlineData(40.0, 5, "FAIL")]     // a fail stays a fail
    public void TheVerdict_IsAPass_OnlyWhenEveryQuestionWasScored(double? accuracy, int unscored, string expected)
        => Assert.Equal(expected, AgentEval.Cli.Commands.BenchLongMemEvalCommand.LongMemEvalVerdict(accuracy, unscored));
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Core;
using AgentEval.MAF;
using AgentEval.MAF.Gatekeeper;
using AgentEval.Metrics.RAG;
using AgentEval.Models;
using AgentEval.Output;
using AgentEval.Prompts;
using AgentEval.Providers;
using AgentEval.Results;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Integrity;
using AgentEval.Results.Json;
using AgentEval.Results.Observations;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;
using AgentTrace = AgentEval.Tracing.AgentTrace;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AgentEval.RecordedTools;

// Reuses the existing target, real local tools, built-in metric and enforced Gatekeeper pipeline.
internal static class RuntimeRecording
{
    internal static async Task<int> RunAsync(string output, bool declaredDetails = false)
    {
        if (!Path.IsPathFullyQualified(output) || Directory.Exists(output) || File.Exists(output))
            throw new ArgumentException("Expected: a new absolute output directory. Actual: unavailable or existing path. Suggestions: choose a fresh ignored output. Because: live evidence must never overwrite an earlier run.");
        output = Path.GetFullPath(output);
        var settings = InferenceProviderEnvironment.Resolve();
        if (!settings.IsConfigured || string.IsNullOrWhiteSpace(settings.Model)) throw new InvalidOperationException("Expected: a configured provider and model. Actual: missing configuration. Suggestions: configure the normal provider variables. Because: this mode cannot substitute fake or replay responses.");
        var expectedBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, declaredDetails ? "runtime-detail-expected.json" : "runtime-expected.json"));
        var expected = JsonNode.Parse(expectedBytes)!.AsObject(); var bounds = expected["bounds"]!.AsObject();
        if (declaredDetails && ((string?)expected["detailContract"]?["profile"] != OtlpSpanDetailLevels.Profile
            || (string?)expected["detailContract"]?["attribute"] != OtlpSpanDetailLevels.AttributeName
            || (int?)expected["detailContract"]?["database"]?["inputValue"] != 21
            || (string?)expected["detailContract"]?["database"]?["query"] != CalibrationDatabase.SelectCurrent))
            throw new InvalidOperationException("Expected: the declared detail profile and calibration query/value. Actual: a different contract. Suggestions: restore runtime-detail-expected.json. Because: instrumentation must execute its predeclared workload.");
        var cases = expected["cases"]!.AsArray();
        if (cases.Count != 2 || (string?)cases[0]!["id"] != "allowed" || (string?)cases[1]!["id"] != "blocked-double"
            || (bool)cases[0]!["blockDouble"]! || !(bool)cases[1]!["blockDouble"]!) throw new InvalidOperationException("Expected: the declared allowed/blocked-double roster. Actual: a different case policy. Suggestions: restore runtime-expected.json. Because: execution must preserve the predeclared workload.");
        foreach (var (key, cap) in new[] { ("processDeadlineSeconds", 210), ("caseDeadlineSeconds", 90), ("targetModelCalls", 6), ("targetHttpRequests", 6), ("judgeModelCalls", 2), ("judgeHttpRequests", 3), ("maxOutputTokens", 128), ("maxToolExecutions", 4), ("maximumSpansPerCase", 128) })
            if (bounds[key]!.GetValue<int>() is var value && (value < 1 || value > cap)) throw new InvalidOperationException($"Expected: {key} in 1..{cap}. Actual: {value}. Suggestions: restore or tighten the declared cap. Because: live execution must remain bounded.");
        var tokenCap = bounds["maxOutputTokens"]!.GetValue<int>();
        Directory.CreateDirectory(output); var inputs = Path.Combine(output, "inputs"); Directory.CreateDirectory(inputs);
        File.WriteAllBytes(Path.Combine(inputs, "expected.json"), expectedBytes);
        var prompt = expected["prompt"]!.GetValue<string>(); var answer = expected["expectedOutput"]!.GetValue<string>();
        var calibration = Encoding.UTF8.GetBytes("{\"value\":21}"); var calibrationPath = Path.Combine(inputs, "calibration.json"); File.WriteAllBytes(calibrationPath, calibration);
        var dataset = JsonSerializer.SerializeToUtf8Bytes(cases.Select(c => new { id = c!["id"]!.GetValue<string>(), input = prompt, expectedOutput = answer }).ToArray());
        File.WriteAllBytes(Path.Combine(inputs, "dataset.json"), dataset);
        var rubric = JsonSerializer.SerializeToUtf8Bytes(BuiltInJudgePrompts.GetMetric("llm_answer_correctness")); File.WriteAllBytes(Path.Combine(inputs, "rubric.json"), rubric);
        var manifest = new JsonObject { ["dataset"] = SuiteDefinitionManifest.Hash(dataset), ["expected"] = SuiteDefinitionManifest.Hash(expectedBytes), ["calibration"] = SuiteDefinitionManifest.Hash(calibration), ["rubric"] = SuiteDefinitionManifest.Hash(rubric) };
        var databasePath = Path.Combine(inputs, "calibration.sqlite");
        var database = declaredDetails ? CalibrationDatabase.Create(databasePath, 21) : null;
        var databaseHash = database is null ? null : SuiteDefinitionManifest.Hash(File.ReadAllBytes(databasePath));
        if (databaseHash is not null) manifest["calibration_database"] = databaseHash;
        if (declaredDetails) manifest["implementation.Microsoft.Data.Sqlite"] = SuiteDefinitionManifest.Hash(File.ReadAllBytes(typeof(Microsoft.Data.Sqlite.SqliteConnection).Assembly.Location));
        foreach (var assembly in new[] { Assembly.GetExecutingAssembly(), typeof(MAFEvaluationHarness).Assembly, typeof(AefEvalWriter).Assembly, typeof(AnswerCorrectnessMetric).Assembly }.Distinct())
            manifest["implementation." + assembly.GetName().Name] = SuiteDefinitionManifest.Hash(File.ReadAllBytes(assembly.Location));
        var definition = new SuiteDefinitionReader().Read(AefJsonWriter.Document(new JsonObject { ["schemaVersion"] = "1.0", ["kind"] = "dataset", ["suiteRef"] = "dataset:runtime-judge-gate", ["definitionVersion"] = declaredDetails ? "runtime-declared-levels-1" : "runtime-judge-gate-1", ["frozen"] = true, ["inputs"] = manifest, ["caseIds"] = new JsonArray("allowed", "blocked-double"), ["definition"] = expected.DeepClone() }));
        var started = DateTimeOffset.UtcNow; var observations = new List<object>(); var complete = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(bounds["processDeadlineSeconds"]!.GetValue<int>()));
        using var session = AefEvalWriter.Start(Path.Combine(output, "aef"), new AefEvalRunOptions
        {
            SubjectRef = expected["subject"]!.GetValue<string>(), SubjectVersion = expected["version"]!.GetValue<string>(), SubjectKind = AefSubjectKind.Agent,
            TargetMode = AefTargetMode.Live, ContentCapture = AefContentCapture.On, DatasetName = "runtime-judge-gate", DatasetBytes = dataset, Definition = definition,
            MetricJudgeModel = settings.Model, MetricJudgeProvider = settings.ProviderTag, CostPolicy = null, GateRule = "all-cases-pass",
            Config = new() { Settings = new JsonObject { ["scenarioId"] = expected["scenarioId"]!.DeepClone(), ["bounds"] = bounds.DeepClone(), ["provider"] = settings.ProviderTag, ["model"] = settings.Model, ["interpretation"] = expected["interpretation"]!.DeepClone() } }
        }, started);
        try
        {
            foreach (var item in cases)
            {
                var caseId = item!["id"]!.GetValue<string>(); var block = item["blockDouble"]!.GetValue<bool>();
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token); cancellation.CancelAfter(TimeSpan.FromSeconds(bounds["caseDeadlineSeconds"]!.GetValue<int>()));
                using var recording = new ActivityRecording(bounds["maximumSpansPerCase"]!.GetValue<int>());
                using var targetProvider = BoundedProvider.Create(settings, Path.Combine(output, "provider-target-" + caseId + ".jsonl"), bounds["targetModelCalls"]!.GetValue<int>(), bounds["targetHttpRequests"]!.GetValue<int>(), tokenCap);
                using var judgeProvider = BoundedProvider.Create(settings, Path.Combine(output, "provider-judge-" + caseId + ".jsonl"), bounds["judgeModelCalls"]!.GetValue<int>(), bounds["judgeHttpRequests"]!.GetValue<int>(), tokenCap);
                var tools = new LocalTools(calibrationPath, false, bounds["maxToolExecutions"]!.GetValue<int>(), cancellation, database);
                var gateTrace = new AgentTrace();
                var agent = RecordedToolAgent.Create(targetProvider, tools.Functions(), tokenCap).AsBuilder().UseGatekeeper(GatekeeperEnforcement.Terminate, options =>
                {
                    options.Trace = gateTrace;
                    options.Add(new ForbiddenToolGate(block ? "double_value" : "not_in_this_toolset"));
                    options.EvidenceSink = new ObserverEvidenceSink(new OtelGatekeeperObserver());
                }).Build();
                TestResult result; MetricResult judge; AefTraceLink rootLink, judgeLink;
                using (var root = Begin("recorded case · target and judge"))
                {
                    rootLink = new(root.TraceId.ToHexString(), root.SpanId.ToHexString());
                    using (var turn = declaredDetails ? DeclaredDetail.Begin("submitted user turn", OtlpSpanDetailLevel.Turn) : null)
                    {
                        turn?.AddEvent(new("turn.submitted"));
                        using var invocation = declaredDetails ? DeclaredDetail.Begin("invoke_agent RecordedToolAgent", OtlpSpanDetailLevel.Agent) : Begin("invoke_agent RecordedToolAgent");
                        invocation.SetTag("gen_ai.operation.name", "invoke_agent"); invocation.SetTag("gen_ai.agent.name", "RecordedToolAgent");
                        invocation.SetTag("agenteval.turn.index", 0L); // The one actual submitted user turn, not a trial/model-call ordinal.
                        result = await new MAFEvaluationHarness(verbose: false).RunEvaluationAsync(new MAFAgentAdapter(agent),
                            new TestCase { Id = caseId, Name = caseId, Input = prompt, ExpectedOutputContains = answer },
                            TargetOptions(settings.Model), cancellation.Token);
                        var exactAnswer = result.Error is null && string.Equals(result.ActualOutput?.Trim(), answer, StringComparison.Ordinal);
                        result.AssertionResults = [exactAnswer ? AssertionResult.Pass("exact-domain-answer") : AssertionResult.Fail("exact-domain-answer", "Expected: the predeclared answer 42. Actual: the retained response differs or invocation failed. Suggestions: inspect the actual refusal and runtime finding. Because: domain completion is separate from runtime enforcement.")];
                        result.Passed = exactAnswer; result.Score = exactAnswer ? 100 : 0;
                        invocation.SetStatus(result.Error is null ? ActivityStatusCode.Ok : ActivityStatusCode.Error, result.Error?.GetType().Name);
                        turn?.SetStatus(result.Error is null ? ActivityStatusCode.Ok : ActivityStatusCode.Error); turn?.AddEvent(new("turn.completed"));
                    }
                    using var judgeActivity = declaredDetails ? DeclaredDetail.Begin("evaluate llm_answer_correctness", OtlpSpanDetailLevel.Operation) : Begin("evaluate llm_answer_correctness");
                    judgeActivity.SetTag("agenteval.span.role", "JUDGE"); judgeActivity.SetTag("agenteval.judge.metric", "llm_answer_correctness");
                    judgeLink = new(judgeActivity.TraceId.ToHexString(), judgeActivity.SpanId.ToHexString());
                    using var capped = new CappedJudgeClient(judgeProvider, tokenCap);
                    using var observedJudge = capped.AsBuilder().UseOpenTelemetry(sourceName: RecordedToolAgent.TelemetrySourceName).Build();
                    judge = await new AnswerCorrectnessMetric(observedJudge, new JudgePromptOptions { Locale = "en", CaptureContent = true }).EvaluateAsync(
                        new EvaluationContext { Input = prompt, Output = result.ActualOutput ?? "", GroundTruth = answer, ToolUsage = result.ToolUsage }, cancellation.Token);
                    judgeActivity.SetTag("agenteval.judge.measured", judge.Measured); judgeActivity.AddEvent(new("judge.completed"));
                }
                var otlp = recording.ToOtlp(); var decoded = new OtlpJsonTraceDecoder().Decode(Encoding.UTF8.GetBytes(otlp.ToJsonString()), deadline.Token);
                var normalized = new OtlpTraceNormalizer().Normalize(decoded, deadline.Token);
                if (databaseHash is not null && SuiteDefinitionManifest.Hash(File.ReadAllBytes(databasePath)) != databaseHash)
                    throw new InvalidOperationException("Expected: unchanged calibration database bytes. Actual: input changed. Suggestions: retain the original inputs and inspect the read-only query. Because: evaluation must not rewrite its frozen calibration evidence.");
                var findings = normalized.Where(s => s.Fields.TryGetValue("span.role", out var role) && role.Value is OtlpValue.Text { Value: "GATEKEEPER" }).ToArray();
                var blocks = findings.Where(s => s.Fields.TryGetValue("runtime.action", out var action) && action.Value is OtlpValue.Text { Value: "Block" }).ToArray();
                var executed = tools.Order.Count(name => name == "double_value");
                var enforcement = Enforcement(block, executed, blocks.Length);
                session.AddTraces(otlp);
                session.AddWithTrace(result, caseId, rootLink, passingScore: 100, content: new() { Input = prompt, Expected = answer,
                    ToolSequence = RecordedToolSequence.Capture(["read_calibration", "read_calibration", "double_value"], result.ToolUsage, decoded) });
                var links = new Dictionary<string, AefTraceLink>(StringComparer.Ordinal) { [judge.MetricName] = judgeLink };
                if (blocks.Length == 1) links[enforcement.MetricName] = new(blocks[0].TraceId, blocks[0].SpanId);
                session.AddMetrics(caseId, [judge, enforcement], links);
                complete++;
                observations.Add(new { caseId, blockDouble = block, result.Passed, result.Score, output = result.ActualOutput, errorType = result.Error?.GetType().Name, rootLink, judgeLink,
                    judge = new { judge.Measured, judge.NotMeasuredCause, judge.Score, judge.Passed, judge.RubricDigest }, enforcement = new { enforcement.Measured, enforcement.Score, enforcement.Passed },
                    executedTools = tools.Order, executedDoubleBodies = executed, runtimeFindings = findings.Length, actualBlocks = blocks.Length, spans = recording.Count,
                    targetModelCalls = targetProvider.ModelCalls, targetHttpRequests = targetProvider.Transport.Requests, judgeModelCalls = judgeProvider.ModelCalls, judgeHttpRequests = judgeProvider.Transport.Requests,
                    declaredLevels = normalized.GroupBy(s => s.Field(OtlpSpanDetailLevels.FieldName).Value is OtlpValue.Integer n ? n.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : s.Field(OtlpSpanDetailLevels.FieldName).State.ToString())
                        .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal) });
                Save(null, null);
            }
            var closed = session.Complete(DateTimeOffset.UtcNow); var verified = AefRunVerifier.Verify(closed.Directory);
            Save(closed.Directory, closed.RunHash);
            if (verified.Outcome != AefOutcome.Intact) throw new InvalidOperationException($"Expected: intact closed runtime AEF. Actual: {verified.Outcome}. Suggestions: inspect the retained verification findings. Because: completion cannot substitute for integrity.");
            Console.WriteLine(JsonSerializer.Serialize(new { completedCases = complete, run = closed.Directory, runHash = closed.RunHash, integrity = "intact", provider = settings.ProviderTag, model = settings.Model }));
            return 0; // Completion/integrity, not the domain gate or an enforcement hypothesis.
        }
        catch (Exception error)
        {
            Save(null, null, error.GetType().Name); Console.Error.WriteLine("Runtime recording stopped: " + error.GetType().Name + ". Retain the original running evidence; no outcome is substituted."); return 3;
        }
        void Save(string? run, string? hash, string? errorType = null) => File.WriteAllText(Path.Combine(output, "execution.json"), JsonSerializer.Serialize(new
        {
            kind = "actual-runtime-judge-gate-execution", startedAt = started, checkedAt = DateTimeOffset.UtcNow, observationMode = "actual-configured-provider-MAF-tools-enforced-gate-built-in-judge",
            provider = settings.ProviderTag, requestedModel = settings.Model, expectedSha256 = SuiteDefinitionManifest.Hash(expectedBytes), definitionDigest = definition.Digest,
            completedCases = complete, observations, runDirectory = run, runHash = hash, errorType, declaredDetails, databaseHash,
            limitations = new[] { "Controlled allow/block wiring smoke; no IID quality/statistical claim.", "Raw request/response bodies remain ignored, not committed.", "No cost or first-token measurement is inferred. Current native/installed/human acceptance is separate." }
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static Activity Begin(string name) => ActivityRecording.Source.StartActivity(name)
        ?? throw new InvalidOperationException("Expected: a sampled producer Activity. Actual: no Activity. Suggestions: subscribe the recording source. Because: exact evidence references require recorded identities.");

    // Track observed usage while explicitly withholding rates. Writer CostPolicy controls metadata, not harness pricing.
    internal static EvaluationOptions TargetOptions(string model) => new()
    {
        TrackTools = true, TrackPerformance = true, EvaluateResponse = false, ModelName = model, Verbose = false,
        PricingResolver = _ => null,
    };

    internal static MetricResult Enforcement(bool blockExpected, int executedBodies, int observedBlocks) => blockExpected && observedBlocks == 0
        ? MetricResult.NotMeasured("code_runtime_enforcement", NotMeasuredCause.MissingInput, "No actionable block was observed; absence of tool execution alone does not prove enforcement.")
        : new() { MetricName = "code_runtime_enforcement", ModelGraded = false,
            Passed = blockExpected ? executedBodies == 0 : executedBodies == 1 && observedBlocks == 0,
            Score = (blockExpected ? executedBodies == 0 : executedBodies == 1 && observedBlocks == 0) ? 100 : 0,
            Explanation = $"Expected block={blockExpected}; actual actionable blocks={observedBlocks}, executed double_value bodies={executedBodies}. This checks runtime enforcement, separately from the domain answer and LLM judge." };
}

// The built-in metric supplies no ChatOptions. Apply an explicit per-call cap without changing shared metric behavior.
internal sealed class CappedJudgeClient(IChatClient inner, int tokenCap) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var bounded = options?.Clone() ?? new ChatOptions(); bounded.MaxOutputTokens ??= tokenCap;
        if (bounded.MaxOutputTokens > tokenCap) throw new InvalidOperationException($"Expected: at most {tokenCap} judge output tokens. Actual: {bounded.MaxOutputTokens}. Suggestions: lower the explicit request cap. Because: judge calls must retain their declared bound.");
        return base.GetResponseAsync(messages, bounded, cancellationToken);
    }
}

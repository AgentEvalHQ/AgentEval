// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using AgentEval.Core;
using AgentEval.MAF;
using AgentEval.Models;
using AgentEval.Output;
using AgentEval.Providers;
using AgentEval.Results;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Integrity;
using AgentEval.Results.Json;
using AgentEval.Results.Observations;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;
using AgentEval.RecordedTools;

if (args.Length == 2 && args[0] == "--runtime") return await RuntimeRecording.RunAsync(args[1]);
if (args.Length == 2 && args[0] == "--runtime-details") return await RuntimeRecording.RunAsync(args[1], declaredDetails: true);
if (args.Length == 1 && args[0] == "--help")
{
    Console.WriteLine("RecordedTools: --run, --runtime or --runtime-details <new absolute ignored output directory>. Requires configured provider; actual network/model calls, no offline replacement. See expected.json, runtime-expected.json, runtime-detail-expected.json and README.md.");
    return 0;
}
if (args.Length != 2 || args[0] != "--run" || !Path.IsPathFullyQualified(args[1]))
    throw new ArgumentException("Expected: --run and a new absolute output path. Actual: arguments differ. Suggestions: use --help. Because: real calls and raw capture storage must be explicit.");
var output = Path.GetFullPath(args[1]);
if (Directory.Exists(output) || File.Exists(output)) throw new ArgumentException("Output must be new; existing evidence is never overwritten.");
var settings = InferenceProviderEnvironment.Resolve();
if (!settings.IsConfigured || string.IsNullOrWhiteSpace(settings.Model)) throw new InvalidOperationException("No configured provider/model; no fake or replay fallback.");
var expectedBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "expected.json"));
var expected = JsonNode.Parse(expectedBytes)!.AsObject();var bounds = expected["bounds"]!;
var trials = expected["trials"]!.GetValue<int>();var requirePasses = expected["requirePasses"]!.GetValue<int>();
var caseId = expected["caseId"]!.GetValue<string>();var prompt = expected["prompt"]!.GetValue<string>();
var answer = expected["expectedOutput"]!.GetValue<string>();
var expectedToolOrder = expected["expectedToolOrder"]!.AsArray().Select(t => t!.GetValue<string>()).ToArray();
if (trials != 3 || requirePasses != 2 || expected["faultSchedule"]!.AsArray().Count != trials) throw new InvalidOperationException("Unsupported predeclared workload.");
if (!expected["faultSchedule"]!.AsArray().Select(x => x!.GetValue<string>()).SequenceEqual(new[] { "first-read-retryable-then-success", "all-reads-unavailable", "first-read-retryable-then-success" }))
    throw new InvalidOperationException("Declared fault schedule differs from this sample implementation.");
foreach (var (key, maximum) in new[] { ("processDeadlineSeconds", 300), ("trialDeadlineSeconds", 90), ("maxModelCallsPerTrial", 6), ("maxTransportRequestsPerTrial", 6), ("maxOutputTokensPerModelCall", 128), ("maxToolExecutionsPerTrial", 4), ("maximumSpansPerTrial", 128) })
    if (bounds[key]!.GetValue<int>() is var value && (value < 1 || value > maximum)) throw new InvalidOperationException("Declared bound is outside this sample's fixed maximum: " + key);
Directory.CreateDirectory(output);var inputs = Path.Combine(output, "inputs");Directory.CreateDirectory(inputs);
File.WriteAllBytes(Path.Combine(inputs, "expected.json"), expectedBytes);
var calibration = JsonSerializer.SerializeToUtf8Bytes(new { value = expected["calibrationValue"]!.GetValue<int>() });
var calibrationPath = Path.Combine(inputs, "calibration.json");File.WriteAllBytes(calibrationPath, calibration);
var dataset = JsonSerializer.SerializeToUtf8Bytes(new[] { new { id = caseId, input = prompt, expectedOutput = answer } });
File.WriteAllBytes(Path.Combine(inputs, "dataset.json"), dataset);
var suiteRef = "dataset:recorded-local-tools";
var manifestInputs = new JsonObject { ["dataset"] = SuiteDefinitionManifest.Hash(dataset), ["expected"] = SuiteDefinitionManifest.Hash(expectedBytes), ["calibration"] = SuiteDefinitionManifest.Hash(calibration) };
foreach (var assembly in new[] { Assembly.GetExecutingAssembly(), typeof(MAFEvaluationHarness).Assembly, typeof(AefEvalWriter).Assembly }.Distinct())
    manifestInputs["implementation." + assembly.GetName().Name] = SuiteDefinitionManifest.Hash(File.ReadAllBytes(assembly.Location));
var definition = new SuiteDefinitionReader().Read(AefJsonWriter.Document(new JsonObject
{
    ["schemaVersion"] = "1.0", ["kind"] = "dataset", ["suiteRef"] = suiteRef, ["definitionVersion"] = "recorded-tools-definition-1", ["frozen"] = true,
    ["inputs"] = manifestInputs, ["caseIds"] = new JsonArray(caseId), ["definition"] = expected.DeepClone(),
}));
var started = DateTimeOffset.UtcNow;
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(bounds["processDeadlineSeconds"]!.GetValue<int>()));
using var session = AefEvalWriter.Start(Path.Combine(output, "aef"), new AefEvalRunOptions
{
    SubjectRef = expected["subject"]!.GetValue<string>(), SubjectVersion = expected["version"]!.GetValue<string>(), SubjectKind = AefSubjectKind.Agent,
    TargetMode = AefTargetMode.Live, ContentCapture = AefContentCapture.On, DatasetName = "recorded-local-tools", DatasetBytes = dataset, Definition = definition,
    Config = new() { Settings = new JsonObject { ["scenarioId"] = expected["scenarioId"]!.DeepClone(), ["faultSchedule"] = expected["faultSchedule"]!.DeepClone(),
        ["trialInterpretation"] = expected["interpretation"]!.DeepClone(), ["provider"] = settings.ProviderTag, ["model"] = settings.Model,
        ["bounds"] = bounds.DeepClone(), ["grading"] = "exact-output-and-executed-tool-order-v1" } },
    Comparisons = new Dictionary<string, AefEvalComparisonPolicy> { [caseId] = new(SuiteDefinitionManifest.Hash(expectedBytes), SuiteDefinitionManifest.Hash(dataset), EvaluationInstrumentKind.Deterministic, settings.Model) },
    GateRule = "all-cases-pass",
}, started, plannedTrials: trials, requirePasses: requirePasses);
var observations = new List<object>();var complete = 0;
try
{
    for (var trial = 0; trial < trials && !deadline.IsCancellationRequested; trial++)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        cancellation.CancelAfter(TimeSpan.FromSeconds(bounds["trialDeadlineSeconds"]!.GetValue<int>()));
        using var recording = new ActivityRecording(bounds["maximumSpansPerTrial"]!.GetValue<int>());
        using var provider = BoundedProvider.Create(settings, Path.Combine(output, $"provider-trial-{trial + 1}.jsonl"), bounds["maxModelCallsPerTrial"]!.GetValue<int>(),
            bounds["maxTransportRequestsPerTrial"]!.GetValue<int>(), bounds["maxOutputTokensPerModelCall"]!.GetValue<int>());
        var tools = new LocalTools(calibrationPath, persistentFault: trial == 1, bounds["maxToolExecutionsPerTrial"]!.GetValue<int>(), cancellation);
        var agent = RecordedToolAgent.Create(provider, tools.Functions(), bounds["maxOutputTokensPerModelCall"]!.GetValue<int>());
        TestResult result;AefTraceLink link;
        using (var root = ActivityRecording.Source.StartActivity("invoke_agent RecordedToolAgent") ?? throw new InvalidOperationException("Invocation Activity was not sampled."))
        {
            root.SetTag("gen_ai.operation.name", "invoke_agent");root.SetTag("gen_ai.agent.name", "RecordedToolAgent");root.SetTag("agenteval.trial", trial);
            link = new(root.TraceId.ToHexString(), root.SpanId.ToHexString());
            result = await new MAFEvaluationHarness(verbose: false).RunEvaluationAsync(new MAFAgentAdapter(agent),
                new TestCase { Id = caseId, Name = caseId, Input = prompt, ExpectedOutputContains = answer },
                new EvaluationOptions { TrackTools = true, TrackPerformance = true, EvaluateResponse = false, ModelName = settings.Model, Verbose = false }, cancellation.Token);
            if (result.Error is null)
            {
                var outputMatches = string.Equals(result.ActualOutput?.Trim(), answer, StringComparison.Ordinal);
                var toolMatches = tools.Order.SequenceEqual(expectedToolOrder, StringComparer.Ordinal);
                result.AssertionResults = [Check("exact-output", outputMatches), Check("executed-tool-order", toolMatches)];
                result.Passed = outputMatches && toolMatches;result.Score = result.Passed ? 100 : 0;
            }
            // The invocation completed even if the code evaluation failed; do not turn its grade into telemetry error.
            if (result.Error is not null) root.SetStatus(ActivityStatusCode.Error, result.Error.GetType().Name);
            else root.SetStatus(ActivityStatusCode.Ok);
        }
        var otlp = recording.ToOtlp();
        // AEF integrity and OTLP semantic validity are separate checks. Refuse bad telemetry before sealing.
        var decoded = new OtlpJsonTraceDecoder().Decode(Encoding.UTF8.GetBytes(otlp.ToJsonString()), deadline.Token);
        var sequence = RecordedToolSequence.Capture(expectedToolOrder, result.ToolUsage, decoded);
        session.AddTraces(otlp);
        session.AddWithTrace(result, caseId, link, passingScore: 100, content: new() { Input = prompt, Expected = answer, ToolSequence = sequence });
        complete++;
        observations.Add(new { trial = trial + 1, result.Passed, output = result.ActualOutput, errorType = result.Error?.GetType().Name,
            traceId = link.TraceId, spanId = link.SpanId, spans = recording.Count, executedTools = tools.Order,
            recordedToolCalls = sequence.Observed?.Count, exactLinkedToolCalls = sequence.Observed?.Count(c => c.Span is not null),
            provider.ModelCalls, httpRequests = provider.Transport.Requests });
        SaveReceipt(null, null);
    }
    var closed = session.Complete(DateTimeOffset.UtcNow, abortReason: complete == trials ? null : "Declared process deadline reached.");
    var verification = AefRunVerifier.Verify(closed.Directory);
    SaveReceipt(closed.Directory, closed.RunHash);
    if (verification.Outcome != AefOutcome.Intact) throw new InvalidOperationException("Closed AEF did not verify intact.");
    Console.WriteLine(JsonSerializer.Serialize(new { completedTrials = complete, run = closed.Directory, runHash = closed.RunHash, outcome = "intact", model = settings.Model, provider = settings.ProviderTag }));
    return complete == trials ? 0 : 3;
}
catch (Exception ex)
{
    SaveReceipt(null, null, ex.GetType().Name);Console.Error.WriteLine("RecordedTools stopped: " + ex.GetType().Name + ". Retain the running evidence and ignored diagnostics; no result is replaced.");return 3;
}

static AssertionResult Check(string name, bool passed) => passed ? AssertionResult.Pass(name) : AssertionResult.Fail(name, "Expected: the predeclared output/tool sequence. Actual: observed values differ. Suggestions: inspect the actual response and recording. Because: the same code oracle applies to every trial.");
void SaveReceipt(string? run, string? hash, string? errorType = null) => File.WriteAllText(Path.Combine(output, "execution.json"), JsonSerializer.Serialize(new
{
    kind = "recorded-tools-live-execution", startedAt = started, checkedAt = DateTimeOffset.UtcNow, observationMode = "live-provider-real-MAF-real-local-tools-declared-faults",
    provider = settings.ProviderTag, requestedModel = settings.Model, expectedSha256 = SuiteDefinitionManifest.Hash(expectedBytes), definitionDigest = definition.Digest,
    sourceAssembly = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
    completedTrials = complete, observations, runDirectory = run, runHash = hash, errorType,
    limitations = new[] { "Controlled non-IID fault schedule; no model quality or significance claim.", "CLI/sample producer; no native Runner, OS-window, human or full G03 acceptance.", "Raw provider bodies remain in this explicit local output; never commit them." },
}, new JsonSerializerOptions { WriteIndented = true }));

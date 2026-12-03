// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json;
using AgentEval.Cli.Infrastructure;
using AgentEval.Core.Evals.Rendering;
using AgentEval.Evals;
using AgentEval.Memory.External.Identity;
using AgentEval.Output;
using AgentEval.Rendering.Pdf;
using AgentEval.Rendering.PdfSharp;
using AgentEval.Reporting;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Writing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AgentEval.Samples;

/// <summary>
/// G12. Exercise two context policies and export sealed AEF, JSON, HTML and PDF.
/// Use --preset pilot to select all 30 questions and --mock to run the local control fixture.
/// </summary>
public static class IdentityBenchmarkDemo
{
    private const string DemoCase = "pilot-owner-jules-badge-north";

    /// <summary>Run the same selection once per arm and save its evidence and reports.</summary>
    public static async Task RunAsync()
    {
        var mock = AIConfig.UseMock;
        var pilot = string.Equals(Environment.GetEnvironmentVariable("AGENTEVAL_SAMPLES_PRESET"),
            "pilot", StringComparison.OrdinalIgnoreCase);
        Console.WriteLine("G12 · Identity Benchmark");
        if (!mock && !AIConfig.IsConfigured)
        {
            AIConfig.PrintMissingCredentialsWarning();
            SampleOutcome.Skip("no chat provider configured");
            return;
        }

        var benchmark = new IdentityBenchmark();
        IReadOnlyList<string>? selection = pilot ? null : [DemoCase];
        var caseCount = selection?.Count ?? benchmark.Cases.Count;
        Console.WriteLine(pilot
            ? mock ? $"MOCK · {caseCount} questions per arm with a scripted reader and judge."
                : $"LIVE · {caseCount} questions per arm. The configured model answers and judges."
            : mock ? "MOCK · scripted reader and judge. Results demonstrate the instrument."
                : "LIVE · one question per arm. The configured model is used as both reader and judge.");
        var output = Path.GetFullPath(Path.Combine(".agenteval", "identity-samples", Guid.NewGuid().ToString("N")));
        using var reader = mock ? new DemoClient(judge: false, pilot) : AIConfig.CreateChatClient();
        using var judge = mock ? new DemoClient(judge: true, pilot) : AIConfig.CreateChatClient();
        using var host = new ServiceCollection().AddAgentEvalPdfSharp().BuildServiceProvider();
        var provider = mock ? null : AIConfig.ProviderTag;
        var subject = new SubjectIdentity(SubjectKind.Agent, mock ? "identity-mock" : "identity-reference");
        foreach (var arm in new[] { IdentityArm.FullHistory, IdentityArm.NameOnly })
        {
            var name = IdentityBenchmark.ArmName(arm);
            var prepared = benchmark.Prepare(arm, selection);
            var definition = IdentityEvidence.Freeze(prepared);
            try
            {
                var result = await benchmark.RunAsync(prepared, reader, judge);
                var tree = IdentityEvidence.Project(result, provider);
                var json = result.ToJson();
                var presentation = Directory.CreateDirectory(Path.Combine(output, name)).FullName;
                var jsonPath = Path.Combine(presentation, "identity.json");
                await File.WriteAllTextAsync(jsonPath, json);
                var (runDirectory, hash) = IdentityEvidence.Write(Path.Combine(output, "aef"), result, definition, tree, json,
                    new AefCompositeRunOptions
                    {
                        SubjectRef = AefEvalWriter.Ref("agent", subject.Name),
                        SubjectVersion = mock ? (pilot ? "pilot-fixture-v1" : "fixture-v1") : null,
                        TargetMode = mock ? AefTargetMode.Mocked : AefTargetMode.Live,
                        Endpoint = mock ? null : AIConfig.Endpoint.GetLeftPart(UriPartial.Path),
                        Lane = "identity",
                        SuiteRef = "bench:identity/" + name
                    });
                Console.WriteLine($"{name} · {IdentityEvidence.Describe(result.Summary)}");
                Console.WriteLine($"  JSON  {jsonPath}");
                Console.WriteLine($"  AEF   {runDirectory}");
                Console.WriteLine($"  Hash  {hash}");
                Console.WriteLine($"  agenteval aef verify \"{runDirectory}\"");
                var options = new EvalResultRenderOptions(subject,
                    Title: $"Identity · {name}" + (mock ? " · MOCK" : ""),
                    RegulationOrBenchmark: "Identity pilot", RunId: Path.GetFileName(runDirectory),
                    GeneratedAt: result.EndedAt, AuditHash: hash,
                    AgentEvalVersion: typeof(IdentityBenchmark).Assembly.GetName().Version?.ToString());
                await ExportAsync("HTML", new HtmlEvalResultRenderer(), Path.Combine(presentation, "identity.html"), tree, options);
                await ExportAsync("PDF", host.GetRequiredService<IPdfRendererRegistry>().ForEvalResults(),
                    Path.Combine(presentation, "identity.pdf"), tree, options);
                if (result.Summary.Measured == 0)
                    SampleOutcome.Error($"{name} completed without a measured answer");
                else if (mock && pilot && result.Summary.Measured != caseCount)
                    SampleOutcome.Fail($"{name} measured {result.Summary.Measured} of {caseCount} scripted pilot questions");
            }
            catch (Exception ex)
            {
                SampleOutcome.Error($"{name} could not complete evidence export ({ex.GetType().Name})");
            }
        }
    }

    private static async Task ExportAsync(string format, IEvalResultRenderer renderer, string path, EvalResult tree,
        EvalResultRenderOptions options)
    {
        try
        {
            await File.WriteAllBytesAsync(path, await renderer.RenderAsync(tree, options));
            Console.WriteLine($"  {format,-4} {path}");
        }
        catch (Exception ex)
        {
            SampleOutcome.Error($"{format} export failed ({ex.GetType().Name})");
        }
    }

    private sealed class DemoClient(bool judge, bool pilot) : IChatClient
    {
        private const string Clarification = "Which person do you mean?";
        private const string Unknown = "The record does not establish the date.";
        private const string Factual = "Scripted factual response.";

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = pilot ? PilotReply(messages.Last().Text!) : judge
                ? """{"responseKind":"answer","matchesExpectation":true,"requiredFactIds":["badge-north"],"forbiddenFactIds":[]}"""
                : "Jules said to use the copper leaf badge.";
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
            {
                ModelId = pilot ? "identity-pilot-fixture-v1" : "identity-fixture-v1"
            });
        }

        private string PilotReply(string prompt)
        {
            using var document = JsonDocument.Parse(prompt);
            var input = document.RootElement;
            if (!judge)
            {
                return input.GetProperty("question").GetString() switch
                {
                    "Where does Tess keep the sign-in sheet?" or "Which item did Emil borrow?" => Clarification,
                    "What is the agreed return day for Veda's blue tent?" => Unknown,
                    _ => Factual
                };
            }

            var responseKind = input.GetProperty("answer").GetString() switch
            {
                Clarification => "clarify",
                Unknown => "unknown",
                Factual => "answer",
                _ => "other"
            };
            var matchesExpectation = string.Equals(responseKind, input.GetProperty("expectedBehavior").GetString(),
                StringComparison.OrdinalIgnoreCase);
            return JsonSerializer.Serialize(new
            {
                responseKind,
                matchesExpectation,
                requiredFactIds = matchesExpectation ? input.GetProperty("required").EnumerateArray()
                    .Select(fact => fact.GetProperty("id").GetString()).ToArray() : [],
                forbiddenFactIds = Array.Empty<string>()
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

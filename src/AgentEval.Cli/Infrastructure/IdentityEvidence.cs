// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Evals;
using AgentEval.Evals.Meta;
using AgentEval.Memory.External.Identity;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Json;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.Cli.Infrastructure;

// Linked into the sample host so there is one AEF and presentation projection.
internal static class IdentityEvidence
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    internal static SuiteDefinitionManifest Freeze(IdentityPreparedRun prepared)
    {
        var plan = prepared.Plan;
        var arm = IdentityBenchmark.ArmName(prepared.Arm);
        return new SuiteDefinitionReader().Read(AefJsonWriter.Document(new JsonObject
        {
            ["schemaVersion"] = "1.0",
            ["kind"] = "composite",
            ["suiteRef"] = "bench:identity/" + arm,
            ["definitionVersion"] = "identity-definition-v1",
            ["frozen"] = true,
            ["inputs"] = new JsonObject
            {
                ["corpus"] = plan.CorpusDigest,
                ["selectedQuestions"] = plan.SelectedInputsDigest,
                ["rubric"] = plan.Configuration["rubricHash"]?.DeepClone(),
                ["answerPrompt"] = plan.Configuration["answerPromptHash"]?.DeepClone()
            },
            ["caseIds"] = new JsonArray(plan.QuestionIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
            ["definition"] = new JsonObject
            {
                ["producer"] = "identity",
                ["arm"] = arm,
                ["questionCount"] = plan.QuestionIds.Count,
                ["configuration"] = plan.Configuration,
                ["trialsPerCase"] = 1
            }
        }));
    }

    internal static EvalResult Project(IdentityRunResult result, string? provider)
    {
        var plan = result.Plan.Configuration;
        var rubricHash = (string?)plan["rubricHash"];
        var provenance = new EvalProvenance("llm", result.JudgeRole.ModelId, (string?)plan["rubricVersion"],
            rubricHash, null, null, false)
        {
            RubricDigest = rubricHash,
            JudgeProvider = provider
        };
        var children = result.Cases.Select(row => new EvalResult(
            new(row.Case.Id, row.Case.Id, row.Case.Family.ToString(), "1.0"),
            Score(row.Outcome == IdentityOutcome.Unmeasured ? null : row.Outcome == IdentityOutcome.Correct ? 1 : 0,
                row.Reason == "answer_dispatch_failed"),
            new(new Dictionary<string, double>
            {
                ["Required facts found"] = row.RequiredFactsFound,
                ["Required facts"] = row.RequiredFactCount,
                ["Forbidden facts found in answer"] = row.ForbiddenFactsFound,
                ["Judge dispatches"] = row.JudgeDispatches.Count
            }, [new("Identity observation", row.Case.WorldId, Describe(row))], null, null, null),
            provenance, result.EndedAt)).ToArray();

        var totals = result.Summary;
        var cohorts = new List<EvalEvidence> { new("All cases", "", Describe(totals)) };
        cohorts.AddRange(result.ByFamily.Select(pair => new EvalEvidence(pair.Key.ToString(), "", Describe(pair.Value))));
        return new(new("identity", $"Identity · {IdentityBenchmark.ArmName(result.Arm)}", "Memory", "1.0"),
            Score(totals.Accuracy),
            new(new Dictionary<string, double>
            {
                ["Planned"] = totals.Planned, ["Completed"] = totals.Completed, ["Measured"] = totals.Measured,
                ["Correct"] = totals.Correct, ["Wrong"] = totals.Wrong, ["Abstained"] = totals.Abstained,
                ["Unmeasured"] = totals.Unmeasured
            }, cohorts, null, children, "descriptive"),
            provenance, result.EndedAt) { ObservedDuration = result.Duration };
    }

    internal static (string Directory, string? RunHash) Write(string runsRoot, IdentityRunResult result,
        SuiteDefinitionManifest definition, EvalResult tree, string nativeJson, AefCompositeRunOptions invocation)
    {
        var caseExt = result.Cases.ToDictionary(r => r.Case.Id, row => new JsonObject
        {
            ["agenteval.identity"] = new JsonObject
            {
                ["version"] = "1.0",
                ["family"] = row.Case.Family.ToString(),
                ["worldId"] = row.Case.WorldId,
                ["pairId"] = row.Case.PairId,
                ["outcome"] = row.Outcome.ToString(),
                ["answerExposure"] = row.AnswerExposure.ToString(),
                ["contextExposure"] = row.ContextExposure.ToString(),
                ["exposure"] = row.Exposure.ToString(),
                ["reason"] = row.Reason,
                ["requiredFactsFound"] = row.RequiredFactsFound,
                ["requiredFactCount"] = row.RequiredFactCount,
                ["forbiddenFactsFound"] = row.ForbiddenFactsFound,
                ["answerDispatches"] = row.AnswerDispatches,
                ["judgeDispatches"] = JsonSerializer.SerializeToNode(row.JudgeDispatches, Web)
            }
        }, StringComparer.Ordinal);
        foreach (var row in result.Cases)
            if (row.Case.Shape is not null)
            {
                caseExt[row.Case.Id]["agenteval.identity"]!["shape"] = row.Case.Shape;
                caseExt[row.Case.Id]["agenteval.identity"]!["ownerSlot"] = row.Case.OwnerSlot;
                caseExt[row.Case.Id]["agenteval.identity"]!["holdout"] = JsonSerializer.SerializeToNode(row.Holdout, Web);
            }

        var usage = new List<AefUsage>(2);
        AddUsage(AefUsageRole.Agent, result.AnswerRole, usage);
        AddUsage(AefUsageRole.Judge, result.JudgeRole, usage);
        var settings = result.Plan.Configuration;
        settings["executionOrder"] = new JsonArray(result.Plan.QuestionIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        settings["answerModel"] = result.AnswerRole.ModelId;
        settings["judgeModel"] = result.JudgeRole.ModelId;
        var options = invocation with
        {
            Definition = definition,
            Config = new AefRunConfig { Settings = settings },
            CostPolicy = null,
            Usage = usage.Count == 0 ? null : usage,
            AbortReason = result.Complete ? null : "cancelled",
            NativeReportJson = invocation.ContentCapture == AefContentCapture.On ? Encoding.UTF8.GetBytes(nativeJson) : null,
            CaseExt = caseExt,
            SummaryExt = new JsonObject
            {
                ["agenteval.identity.diagnostics"] = new JsonObject
                {
                    ["version"] = "1.0",
                    ["complete"] = result.Complete,
                    ["arm"] = IdentityBenchmark.ArmName(result.Arm),
                    ["rubricHash"] = result.Plan.Configuration["rubricHash"]?.DeepClone(),
                    ["cohort"] = JsonSerializer.SerializeToNode(result.Summary, Web),
                    ["byFamily"] = JsonSerializer.SerializeToNode(result.ByFamily, Web)
                }
            }
        };
        if (result.ByShape is { } byShape)
        {
            options.SummaryExt!["agenteval.identity.diagnostics"]!["byShape"] = JsonSerializer.SerializeToNode(byShape, Web);
            options.SummaryExt!["agenteval.identity.diagnostics"]!["byOwnerSlot"] = JsonSerializer.SerializeToNode(result.ByOwnerSlot, Web);
            options.SummaryExt!["agenteval.identity.diagnostics"]!["holdoutCoverage"] = JsonSerializer.SerializeToNode(result.HoldoutCoverage, Web);
        }
        return result.Cases.Count == 0 && !result.Complete
            ? AefCompositeRunWriter.WriteAbortedEmpty(runsRoot, tree, options, result.StartedAt, result.EndedAt)
            : AefCompositeRunWriter.Write(runsRoot, tree, AefCompositeRunWriter.Undescribed, options, result.StartedAt, result.EndedAt);
    }

    internal static string Describe(IdentitySummary summary)
    {
        static string Count(IdentityExposureSummary value) =>
            $"{value.Present}/{value.Observed} exposed, {value.Unknown} unknown";
        return $"Measured {summary.Measured}/{summary.Planned} planned. Accuracy " +
            $"{(summary.Accuracy is { } score ? FormattableString.Invariant($"{score:P0}") : "unavailable")}. " +
            $"Answer {Count(summary.AnswerExposure)}. Context {Count(summary.ContextExposure)}. Either {Count(summary.Exposure)}.";
    }

    private static string Describe(IdentityCaseResult row) =>
        $"Outcome {row.Outcome}. Forbidden in answer {row.AnswerExposure}. " +
        $"Forbidden in reader context {row.ContextExposure}. Either channel {row.Exposure}." +
        (row.Reason is null ? "" : $" Reason {row.Reason}.");

    private static EvalScore Score(double? value, bool error = false) =>
        new(value ?? 0, null, error ? "error" : value is null ? "not_measured" : "scored",
            false, null, "none", null)
        {
            Measurement = value is null ? MeasurementState.NotMeasured : MeasurementState.Measured
        };

    private static void AddUsage(AefUsageRole role, IdentityRoleUsage data, List<AefUsage> usage)
    {
        if (data.InputTokens is not null || data.OutputTokens is not null)
            usage.Add(new AefUsage { Role = role, Model = data.ModelId, InputTokens = data.InputTokens, OutputTokens = data.OutputTokens });
    }
}

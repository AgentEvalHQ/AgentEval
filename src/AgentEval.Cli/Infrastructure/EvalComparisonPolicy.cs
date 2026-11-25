// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Models;
using AgentEval.Output;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Json;
using AgentEval.Results.Suites;

namespace AgentEval.Cli.Infrastructure;

// Capture grading configuration while the original dataset and resolved implementation are available.
// Neither target sampling settings nor observed outputs/scores contribute to the evaluation policy.
internal static class EvalComparisonPolicy
{
    internal static IReadOnlyDictionary<string, AefEvalComparisonPolicy> Capture(IReadOnlyList<DatasetTestCase> cases,
        IReadOnlyList<string> ids, SuiteDefinitionManifest definition, bool harnessJudge, string? metrics, string? subjectModel)
    {
        var declared = definition.ToJson();
        var implementations = new JsonObject();
        foreach (var item in declared["inputs"]!.AsObject().Where(item => item.Key != "dataset"))
            implementations[item.Key] = item.Value?.DeepClone();
        var named = metrics?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        // An unnamed or mixed model metric must not be reclassified as code merely because the harness judge is absent.
        var kind = harnessJudge ? EvaluationInstrumentKind.Model
            : named.Any(name => !name.StartsWith("code_", StringComparison.Ordinal) && !name.StartsWith("embed_", StringComparison.Ordinal))
                ? EvaluationInstrumentKind.Unknown : EvaluationInstrumentKind.Deterministic;
        var result = new Dictionary<string, AefEvalComparisonPolicy>(StringComparer.Ordinal);
        for (var i = 0; i < cases.Count; i++)
        {
            var item = cases[i];
            var policy = new JsonObject
            {
                ["version"] = "agenteval.cli-eval-policy/1", ["suiteRef"] = definition.SuiteRef,
                ["definitionVersion"] = definition.DefinitionVersion, ["implementations"] = implementations.DeepClone(),
                ["evaluation"] = declared["definition"]!.DeepClone(),
                ["passingScore"] = item.ToTestCase().PassingScore,
                ["criteria"] = JsonSerializer.SerializeToNode(item.EvaluationCriteria),
                ["expectedTools"] = JsonSerializer.SerializeToNode(item.ExpectedTools),
                ["toolGroundTruth"] = JsonSerializer.SerializeToNode(item.GroundTruth),
            };
            var stimulus = new JsonObject
            {
                ["version"] = "agenteval.cli-eval-stimulus/1", ["input"] = item.Input,
                ["expected"] = item.ExpectedOutput, ["context"] = JsonSerializer.SerializeToNode(item.Context),
            };
            result.Add(ids[i], new(SuiteDefinitionManifest.Hash(AefJsonWriter.Document(policy)),
                SuiteDefinitionManifest.Hash(AefJsonWriter.Document(stimulus)), kind, subjectModel));
        }
        return result;
    }
}

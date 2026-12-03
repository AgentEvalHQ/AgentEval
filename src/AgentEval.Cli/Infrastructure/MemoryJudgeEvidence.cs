// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Memory.External.Models;

namespace AgentEval.Cli.Infrastructure;

internal static class MemoryJudgeEvidence
{
    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    internal static JsonObject? AddSummary(JsonObject? summary, BenchmarkJudgeIntegrity? integrity, BenchmarkRoleModels? roles)
    {
        if (integrity is null && roles is null)
            return summary;
        summary ??= new JsonObject();
        if (integrity is not null)
            summary["agenteval.memoryJudgeIntegrity"] = JsonSerializer.SerializeToNode(integrity, s_json);
        if (roles is not null)
            summary["agenteval.memoryRoleModels"] = JsonSerializer.SerializeToNode(roles, s_json);
        return summary;
    }

    internal static IReadOnlyDictionary<string, JsonObject>? AddCases(
        IReadOnlyList<QuestionResult> questions, IReadOnlyDictionary<string, JsonObject>? cases = null)
    {
        Dictionary<string, JsonObject>? updated = null;
        foreach (var question in questions)
        {
            var dispatches = question.JudgeDispatches;
            var verdict = question.JudgeVerdict;
            if (dispatches is not { Count: > 0 } && verdict is null)
                continue;
            updated ??= cases is null ? new(StringComparer.Ordinal) : new(cases, StringComparer.Ordinal);
            var extension = updated.TryGetValue(question.QuestionId, out var existing)
                ? existing.DeepClone().AsObject()
                : new JsonObject();
            if (dispatches is { Count: > 0 })
                extension["agenteval.memoryJudgeDispatches"] = JsonSerializer.SerializeToNode(dispatches, s_json);
            if (verdict is not null)
                extension["agenteval.memoryJudgeVerdict"] = JsonSerializer.SerializeToNode(verdict, s_json);
            updated[question.QuestionId] = extension;
        }
        return updated ?? cases;
    }

    internal static void Print(BenchmarkJudgeIntegrity? integrity, string arm)
    {
        if (integrity is null)
            return;
        var label = integrity.LimitExceeded ? "NOT CLEAN" : "observed";
        var reasons = string.Join(", ", integrity.InconclusiveByReason
            .Select(reason => $"{(reason.Key == JudgeDispatchOutcome.CutOff ? "cut off" : reason.Key.ToString())}: {reason.Value}"));
        Console.WriteLine($"   Judge integrity ({arm}): {label}, {integrity.Inconclusive}/{integrity.ApplicableQuestions} inconclusive");
        if (reasons.Length > 0)
            Console.WriteLine($"   Final judge failure reasons: {reasons}");
    }
}

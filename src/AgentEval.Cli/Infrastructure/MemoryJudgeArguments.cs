// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.CommandLine;
using AgentEval.Memory.External.Models;

namespace AgentEval.Cli.Infrastructure;

internal sealed class MemoryJudgeArguments
{
    private readonly Option<int?> _budget = new("--judge-max-output-tokens")
    {
        Description = "Set the initial judge output-token budget (1–4096) and record each dispatch budget."
    };

    private readonly Option<string?> _inconclusive = new("--max-inconclusive")
    {
        Description = "Withhold the benchmark headline if judge-inconclusive questions exceed this count or percentage (for example 2 or 5%)."
    };

    internal Option<bool> CaptureRoleModels { get; } = new("--capture-role-models")
    {
        Description = "Record model and provider metadata separately for the answer and judge clients."
    };

    internal Option<bool> CaptureJudgeVerdict { get; } = new("--capture-judge-verdict")
    {
        Description = "Record the terminal parsed judge verdict or failure as content-free evidence."
    };

    internal MemoryJudgeArguments(Command command)
    {
        command.Add(_budget);
        command.Add(_inconclusive);
        command.Add(CaptureRoleModels);
        command.Add(CaptureJudgeVerdict);
    }

    internal bool TryRead(ParseResult parsed, out int? budget, out JudgeInconclusiveLimit? limit)
    {
        budget = parsed.GetValue(_budget);
        limit = null;
        if (budget is < 1 or > ExternalBenchmarkOptions.MaximumJudgeOutputTokens)
        {
            Console.Error.WriteLine($"--judge-max-output-tokens must be between 1 and {ExternalBenchmarkOptions.MaximumJudgeOutputTokens}.");
            return false;
        }

        if (parsed.GetValue(_inconclusive) is not { } text)
            return true;
        if (!JudgeInconclusiveLimit.TryParse(text, out var parsedLimit))
        {
            Console.Error.WriteLine("--max-inconclusive expects a nonnegative count or a whole percentage from 0% to 100%.");
            return false;
        }
        limit = parsedLimit;
        return true;
    }
}

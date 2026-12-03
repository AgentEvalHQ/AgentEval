// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Globalization;
using System.Text.Json.Serialization;

namespace AgentEval.Memory.External.Models;

/// <summary>Maximum judge-inconclusive questions permitted in a benchmark arm.</summary>
/// <param name="Value">Maximum count or whole percentage of applicable questions (inclusive).</param>
/// <param name="IsPercentage">Whether the value represents a percentage.</param>
public readonly record struct JudgeInconclusiveLimit(int Value, bool IsPercentage = false)
{
    /// <summary>Reads a nonnegative decimal count or a whole percentage followed by a percent sign.</summary>
    public static bool TryParse(string? text, out JudgeInconclusiveLimit limit)
    {
        limit = default;
        var value = text.AsSpan();
        var isPercentage = value.EndsWith("%", StringComparison.Ordinal);
        if (isPercentage)
            value = value[..^1];
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int maximum) ||
            (isPercentage && maximum > 100))
            return false;

        limit = new JudgeInconclusiveLimit(maximum, isPercentage);
        return true;
    }

    internal void Validate()
    {
        if (Value < 0 || (IsPercentage && Value > 100))
            throw new ArgumentOutOfRangeException(nameof(Value), Value,
                "Expected: a nonnegative count or a percentage from 0 to 100. Actual: outside the allowed range. Suggestions: use a count or a percentage in range. Because: cleanliness is evaluated against applicable questions.");
    }

    internal bool ExceededBy(int count, int applicableQuestions)
        => IsPercentage ? (long)count * 100 > (long)Value * applicableQuestions : count > Value;
}

/// <summary>Content-free judge integrity diagnostics for one completed benchmark arm.</summary>
public sealed class BenchmarkJudgeIntegrity
{
    /// <summary>Version of this projection.</summary>
    public string SchemaVersion => "1.0";

    /// <summary>Selected questions minus explicitly unrun questions.</summary>
    public required int ApplicableQuestions { get; init; }

    /// <summary>Measured correct outcomes, excluding LongMemEval's separately counted successful abstentions.</summary>
    public required int Correct { get; init; }

    /// <summary>Measured wrong outcomes, including missed and premature TypedMemEval outcomes.</summary>
    public required int Wrong { get; init; }

    /// <summary>TypedMemEval abstentions or successful LongMemEval abstention probes.</summary>
    public required int Abstained { get; init; }

    /// <summary>Questions without a usable judge verdict after agent completion.</summary>
    public required int Inconclusive { get; init; }

    /// <summary>Explicitly unrun questions.</summary>
    public required int Unrun { get; init; }

    /// <summary>Questions where the agent failed before judging.</summary>
    public required int AgentFailures { get; init; }

    /// <summary>One final failure reason for each judge-inconclusive question.</summary>
    public required IReadOnlyDictionary<JudgeDispatchOutcome, int> InconclusiveByReason { get; init; }

    /// <summary>Configured initial budget. Actual retry and fallback budgets appear on question dispatches.</summary>
    public required int JudgeMaxOutputTokens { get; init; }

    /// <summary>Configured limit when evaluation of a limit was requested.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JudgeInconclusiveLimit? MaxInconclusive { get; init; }

    /// <summary>Whether the configured limit was exceeded.</summary>
    public bool LimitExceeded => MaxInconclusive is { } limit && limit.ExceededBy(Inconclusive, ApplicableQuestions);

    internal static BenchmarkJudgeIntegrity? Create(
        IReadOnlyList<QuestionResult> questions, ExternalBenchmarkOptions options)
    {
        if (!options.RecordsJudgeDispatches)
            return null;

        int correct = 0, wrong = 0, abstained = 0, unrun = 0, agentFailures = 0, inconclusive = 0;
        var reasons = new SortedDictionary<JudgeDispatchOutcome, int>();
        foreach (var question in questions)
        {
            var typedOutcome = question.TypedOutcome?.Outcome;
            if (typedOutcome == TypedMemEvalOutcome.Unrun)
            {
                unrun++;
            }
            else if (question.ExecutionStatus == QuestionExecutionStatus.AgentError)
            {
                agentFailures++;
            }
            else if (question.JudgeStatus is not (JudgeOutcomeStatus.Yes or JudgeOutcomeStatus.No))
            {
                inconclusive++;
                var reason = FinalFailure(question);
                reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
            }
            else if (typedOutcome == TypedMemEvalOutcome.Abstained ||
                     (typedOutcome is null && question.IsAbstention && question.Correct is true))
            {
                abstained++;
            }
            else if (question.Correct is true)
            {
                correct++;
            }
            else
            {
                wrong++;
            }
        }

        return new BenchmarkJudgeIntegrity
        {
            ApplicableQuestions = questions.Count - unrun,
            Correct = correct,
            Wrong = wrong,
            Abstained = abstained,
            Inconclusive = inconclusive,
            Unrun = unrun,
            AgentFailures = agentFailures,
            InconclusiveByReason = reasons,
            JudgeMaxOutputTokens = options.JudgeMaxOutputTokens,
            MaxInconclusive = options.MaxInconclusive
        };
    }

    private static JudgeDispatchOutcome FinalFailure(QuestionResult question)
    {
        // The last dispatch of each predicate is its terminal disposition. A recovered cutoff
        // must not obscure a different predicate's actual failure.
        var terminalFailure = question.JudgeDispatches?
            .GroupBy(dispatch => dispatch.PredicateIndex)
            .Select(predicate => predicate.Last())
            .LastOrDefault(dispatch => dispatch.Outcome != JudgeDispatchOutcome.Verdict);
        return terminalFailure?.Outcome ?? JudgeDispatchOutcome.Invalid;
    }
}

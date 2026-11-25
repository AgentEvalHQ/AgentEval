// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Output;
using AgentEval.Results.Adapters.Comparison;
using AgentEval.Results.Writing;

namespace AgentEval.Results.Adapters.Native;

/// <summary>Case policy captured before execution; no observed score or subject configuration contributes to its identity.</summary>
/// <param name="EvaluationPolicyDigest">Versioned digest of the applied grading rules and measurement protocol.</param>
/// <param name="StimulusHash">Captured input/reference identity; omitted from evidence when content capture is off.</param>
/// <param name="InstrumentKind">Known configured score instrument; Unknown never means deterministic.</param>
/// <param name="SubjectModel">Known subject model for self-grading attribution, otherwise null.</param>
public sealed record AefEvalComparisonPolicy(string EvaluationPolicyDigest, string? StimulusHash,
    EvaluationInstrumentKind InstrumentKind, string? SubjectModel = null);

public static partial class AefEvalWriter
{
    private static AefResult WithComparison(AefResult line, AefEvalComparisonPolicy? policy,
        AefContentCapture capture, bool selected, double? effectiveBar = null, AefAnnotator? scoreAnnotator = null,
        string? trialScoreAggregation = null)
    {
        if (policy is null) return line;
        var evaluator = line.Evaluator.Version is null
            ? new AefEvaluator(line.Evaluator.Id, AefConverter.Version) : line.Evaluator;
        // Composite roots intentionally omit their AEF annotator: their children name the graders.
        // The producer still knows who supplied the selected score, independently of the root's own decision.
        var annotator = scoreAnnotator ?? line.Annotator;
        var kind = annotator?.Kind == AefAnnotatorKind.Llm ? EvaluationInstrumentKind.Model
            : annotator?.Kind == AefAnnotatorKind.Code ? EvaluationInstrumentKind.Deterministic
            : annotator is not null ? EvaluationInstrumentKind.Unknown : policy.InstrumentKind;
        var facts = new ComparabilityFacts(evaluator.Id, evaluator.Version!)
        {
            EffectiveBar = effectiveBar, EvaluationPolicyDigest = policy.EvaluationPolicyDigest, InstrumentKind = kind,
            Judge = annotator is { Kind: AefAnnotatorKind.Llm, Model: { } model }
                ? JudgeFingerprint.For(model, annotator.RubricDigest, policy.SubjectModel) : null,
        };
        var extensions = AefComparisonMetadata.AttachRecorded(line.Ext, facts, capture, selected,
            selected ? line.CaseId! : line.CaseId + "/" + line.Path,
            line.Scores?.FirstOrDefault()?.Metric ?? ScoreMetric, policy.StimulusHash);
        if (trialScoreAggregation is not null) extensions[AefComparisonMetadata.Extension]!.AsObject()["trialScoreAggregation"] = trialScoreAggregation;
        return line with
        {
            Evaluator = evaluator,
            Ext = extensions,
        };
    }
}

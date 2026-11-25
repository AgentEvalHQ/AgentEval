// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Results.Writing;
using AgentEval.Results.ToolSequences;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentEval.Results.Adapters.Native;

/// <summary>Optional observed content. Native writers persist it only with content capture explicitly on.</summary>
public sealed record AefNativeContent
{
    /// <summary>The input actually supplied to the subject.</summary>
    public string? Input { get; init; }
    /// <summary>The subject's observed response.</summary>
    public string? Output { get; init; }
    /// <summary>The expected response supplied by the dataset.</summary>
    public string? Expected { get; init; }
    /// <summary>Observed grading rationale, when available.</summary>
    public string? JudgeReasoning { get; init; }
    /// <summary>Additional evaluation detail, serialized by its producer.</summary>
    public string? Document { get; init; }
    /// <summary>The recorded conversation transcript, when the producer retains one.</summary>
    public string? Transcript { get; init; }
    /// <summary>Individual observed tool calls, serialized without exception objects.</summary>
    public IReadOnlyList<string>? ToolCalls { get; init; }
    /// <summary>Explicit expected policy and independent observed calls, persisted as one versioned captured document cited by this exact result.</summary>
    public AefToolSequenceDocument? ToolSequence { get; init; }

    internal static AefResult Attach(AefRunWriter writer, AefResult line, AefNativeContent? content)
    {
        if (content is null) return line;
        var prior = line.Evidence?.Count ?? 0;
        // One attachment avoids resetting the writer's per-attachment evidence-ID ordinal.
        // The iterator is not evaluated at all by a content-off writer.
        var attached = writer.AttachContent(line, Items());
        if (content.ToolSequence is null || (attached.Evidence?.Count ?? 0) == prior) return attached;
        var ext = (JsonObject?)attached.Ext?.DeepClone() ?? new JsonObject();
        ext[AefToolSequenceCodec.Extension] = new JsonObject { ["version"] = 1, ["evidenceId"] = attached.Evidence![prior] };
        return attached with { Ext = ext };

        IEnumerable<AefTextEvidence> Items()
        {
            if (content.ToolSequence is { } sequence)
            {
                if (line.Ext?.ContainsKey(AefToolSequenceCodec.Extension) == true)
                    throw new AefInputException("Expected: one explicit tool-sequence declaration per result. Actual: extension already exists. Suggestions: preserve the original declaration and attach once. Because: captured evidence cannot silently replace another policy.");
                // First cited item keeps this bounded structured document inside the preview-item budget.
                yield return new(AefEvidenceKind.Document, Encoding.UTF8.GetString(AefToolSequenceCodec.Write(sequence)));
            }
            yield return new(AefEvidenceKind.Input, content.Input);
            yield return new(AefEvidenceKind.Output, content.Output);
            yield return new(AefEvidenceKind.Expected, content.Expected);
            yield return new(AefEvidenceKind.JudgeReasoning, content.JudgeReasoning);
            yield return new(AefEvidenceKind.Document, content.Document);
            yield return new(AefEvidenceKind.Transcript, content.Transcript);
            foreach (var call in content.ToolCalls ?? []) yield return new(AefEvidenceKind.ToolCall, call);
        }
    }
}

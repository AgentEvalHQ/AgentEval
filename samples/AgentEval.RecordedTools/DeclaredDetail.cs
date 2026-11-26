// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Diagnostics;
using AgentEval.Results.Observations;

namespace AgentEval.RecordedTools;

// Only the owner creating this boundary declares its level; the recorder never backfills other Activities.
internal static class DeclaredDetail
{
    internal static Activity Begin(string name, OtlpSpanDetailLevel level)
    {
        if (!Enum.IsDefined(level)) throw new ArgumentOutOfRangeException(nameof(level),
            "Expected: a declared L0-L4 boundary. Actual: undefined level. Suggestions: use OtlpSpanDetailLevel. Because: instrumentation must not invent a level.");
        var activity = ActivityRecording.Source.StartActivity(name)
            ?? throw new InvalidOperationException("Expected: a sampled producer-owned Activity. Actual: no Activity. Suggestions: subscribe the recording source. Because: declared boundaries require real recorded identities.");
        activity.SetTag(OtlpSpanDetailLevels.AttributeName, (int)level);
        activity.AddEvent(new("detail.started"));
        return activity;
    }
}

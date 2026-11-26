// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using AgentEval.Results.Integrity;
using AgentEval.Results.Signatures;

namespace AgentEval.Results.Tests.Integrity;

public partial class EffectiveViewTests
{
    [Theory]
    [InlineData("override")] [InlineData("adjudicate")] [InlineData("approve")] [InlineData("reject")]
    public void Historical_FutureStateAndReview_AppliesOnlyAtItsDeclaredTimeWithoutChangingCanonicalView(string kind)
    {
        using var run = Sealed();
        var decision = kind is "override" or "adjudicate" ? State("ov_future", kind, TestRun.R3, "warn")
            : TestRun.Event("ov_future", kind, new JsonObject { ["result"] = TestRun.R3 });
        decision["at"] = "2026-10-09T12:00:00Z"; run.AppendBatch([decision]);
        var historical = EffectiveView.ComputeHistorical(run.Dir, Now, null);
        var boundary = EffectiveView.ComputeHistorical(run.Dir, AefTime.Parse("2026-10-09T12:00:00Z"), null);
        var canonical = View(run);
        Assert.Empty(historical.Results); Assert.Empty(historical.Reviews);
        Assert.Single(historical.Assurance); Assert.Equal(canonical.Assurance, historical.Assurance);
        if (kind is "override" or "adjudicate")
        { Assert.Equal("warn", Assert.Single(boundary.Results).EffectiveState); Assert.Equal(canonical.Results, boundary.Results); }
        else { Assert.Equal(kind, Assert.Single(boundary.Reviews).Status); Assert.Equal(canonical.Reviews, boundary.Reviews); }
    }

    [Fact]
    public void Historical_BackdatedDeclarations_KeepFileOrderInsteadOfSortingTimestamps()
    {
        using var run = Sealed();
        var first = State("ov_first", "override", TestRun.R3, "passed"); first["at"] = "2026-10-07T12:00:00Z";
        var second = State("ov_second", "adjudicate", TestRun.R3, "warn"); second["at"] = "2026-10-06T12:00:00Z";
        var future = State("ov_future", "override", TestRun.R3, "error"); future["at"] = "2026-10-09T12:00:00Z";
        run.AppendBatch([first, second, future]);
        var historical = EffectiveView.ComputeHistorical(run.Dir, Now, null);
        Assert.Equal("warn", Assert.Single(historical.Results).EffectiveState);
        Assert.Equal("ov_second", historical.Results[0].Event);
        Assert.Equal("error", Assert.Single(View(run).Results).EffectiveState);
        Assert.Equal(3, historical.Assurance.Count);
    }

    [Fact]
    public void Historical_FutureAuthorizedRedaction_RemainsWithheldEvenBeforeItsDeclaredTime()
    {
        using var signer = EcdsaP256Signer.Generate(); using var run = Sealed();
        var redaction = Redact(); redaction["at"] = "2026-10-09T12:00:00Z";
        run.AppendBatch([redaction], signer); run.Delete(TestRun.ReasoningPath);
        var policy = TestRun.Policy(signer, redact: true);
        var historical = EffectiveView.ComputeHistorical(run.Dir, Now, policy);
        Assert.Equal([TestRun.ReasoningSha], historical.Withheld);
        Assert.Equal(View(run, policy).Withheld, historical.Withheld);
        Assert.Equal("signed", Assert.Single(historical.Assurance).Shown);
        Assert.Equal(AefOutcome.Intact, run.Verify(policy).Outcome);
    }

    [Fact]
    public void Historical_Waivers_RetainTheirCompleteIntervalsAndFutureInactiveState()
    {
        using var run = Sealed();
        run.AppendBatch([Waive("ov_future", "REQ-1", "2026-10-10T00:00:00Z", "2026-10-09T00:00:00Z")]);
        var historical = EffectiveView.ComputeHistorical(run.Dir, Now, null);
        Assert.False(Assert.Single(historical.Waivers).Active);
        Assert.True(Assert.Single(EffectiveView.ComputeHistorical(run.Dir, AefTime.Parse("2026-10-09T00:00:00Z"), null).Waivers).Active);
        Assert.Single(historical.Assurance);
    }

    [Fact]
    public void Historical_InvalidViewTime_RefusesInsteadOfInferringNow()
    {
        using var run = Sealed();
        Assert.Throws<ArgumentException>(() => EffectiveView.ComputeHistorical(run.Dir, new AefTime(0, -1), null));
    }
}

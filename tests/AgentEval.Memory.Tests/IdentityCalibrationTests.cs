// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Memory.External.Identity;
using Xunit;

namespace AgentEval.Memory.Tests;

public sealed class IdentityCalibrationTests
{
    [Fact]
    public void CompareByWorld_PairedRows_KeepsWorldsAsResamplingUnits()
    {
        var pairs = new (string World, bool OracleCorrect, bool OtherCorrect)[]
        {
            ("a", true, false), ("a", true, false), ("b", false, true)
        };
        var result = IdentityCalibration.CompareByWorld(pairs);
        Assert.Equal(2, result.Worlds);
        Assert.Equal(3, result.Questions);
        Assert.Equal(1d / 3, result.Delta, 12);
        Assert.Equal(-1, result.Low95);
        Assert.Equal(1, result.High95);
        Assert.Equal(result, IdentityCalibration.CompareByWorld(pairs));
    }

    [Fact]
    public void Evaluate_PilotRoster_RequiresHoldoutForAdmission()
    {
        var error = Assert.Throws<ArgumentException>(() => IdentityCalibration.Evaluate(new IdentityBenchmark(), []));
        Assert.Contains("holdout", error.Message);
    }
}

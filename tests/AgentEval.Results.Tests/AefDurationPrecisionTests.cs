// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Results.Checkpoints;
using AgentEval.Results.Requirements;
using AgentEval.Results.Schemas;

namespace AgentEval.Results.Tests;

public sealed class AefDurationPrecisionTests
{
    [Theory]
    [InlineData("PT1S", 1L)]
    [InlineData("PT30S", 30L)]
    [InlineData("PT90S", 90L)]
    [InlineData("PT1M30S", 90L)]
    [InlineData("PT1H2S", 3602L)]
    [InlineData("P1DT2H3M4S", 93784L)]
    [InlineData("PT99999S", 99999L)]
    [InlineData("PT0S", 0L)]
    [InlineData("P0D", 0L)]
    [InlineData("PT0M", 0L)]
    [InlineData("P14D", 1209600L)]
    [InlineData("PT36H", 129600L)]
    [InlineData("PT90M", 5400L)]
    [InlineData("P1DT12H30M", 131400L)]
    [InlineData("P99999D", 8639913600L)]
    public void Seconds_WholeSecondAndExistingDurations_AgreeWithBothArtifactSchemas(string text, long seconds)
    {
        Assert.Equal(seconds, AefDuration.Seconds(text));
        foreach (var schema in new[] { "checkpoint", "run-plan" })
        {
            var document = Artifact(schema, text);
            Assert.Null(AefSchemas.Writer.Validate(schema, document));
            Assert.Null(AefSchemas.Reader.Validate(schema, document));
        }
    }

    [Theory]
    [InlineData("P")]
    [InlineData("PT")]
    [InlineData("P1DT")]
    [InlineData("PT1.5S")]
    [InlineData("P1S")]
    [InlineData("P1W")]
    [InlineData("P1M")]
    [InlineData("PT1S1M")]
    [InlineData("PT1M1H")]
    [InlineData("PT1S1S")]
    [InlineData("PT-1S")]
    [InlineData("PT100000S")]
    [InlineData("PT١S")]
    [InlineData("PT1Sx")]
    [InlineData("PT1S\n")]
    [InlineData("PT1M\n")]
    public void Seconds_MalformedDuration_IsRejectedAcrossRuntimeAndSchemas(string text)
    {
        Assert.Throws<FormatException>(() => AefDuration.Seconds(text));
        foreach (var schema in new[] { "checkpoint", "run-plan" })
        {
            var document = Artifact(schema, text);
            Assert.NotNull(AefSchemas.Writer.Validate(schema, document));
            Assert.NotNull(AefSchemas.Reader.Validate(schema, document));
        }
    }

    [Fact]
    public void Checkpoint_NinetySecondCatalogueFreshness_PreservesTheNanosecondBoundary()
    {
        var catalogue = new RequirementCatalogueReader().Read(Encoding.UTF8.GetBytes("""
            {"schemaVersion":"1.0","requirements":[{"id":"probe:freshness",
             "selector":{"lane":"quality","metric":"code_probe","path":"case"},
             "acceptance":{"kind":"threshold","operator":">=","value":1},
             "aggregation":{"kind":"all","missing":"not_measured"},"freshnessSeconds":90}]}
            """));
        const string duration = "PT1M30S";
        Assert.Equal(catalogue.Requirements.Single().FreshnessSeconds, AefDuration.Seconds(duration));
        Assert.Null(AefSchemas.Writer.Validate("checkpoint", Artifact("checkpoint", duration)));
        var input = new CheckpointDecisionInput("git:generated-probe", AefTime.Parse("2026-11-26T12:01:30Z"),
            [new("quality", true, new(LaneEvidenceStatus.Passed, "git:generated-probe",
                AefTime.Parse("2026-11-26T12:00:00Z")), duration)]);

        Assert.Equal(CheckpointOutcome.Approved, CheckpointDecision.Decide(input).Outcome);
        var stale = CheckpointDecision.Decide(input with { EvaluatedAt = AefTime.Parse("2026-11-26T12:01:30.000000001Z") });
        Assert.Equal(CheckpointOutcome.Expired, stale.Outcome);
        Assert.Equal(LaneStatus.Stale, Assert.Single(stale.Lanes).Status);
    }

    private static JsonObject Artifact(string schema, string duration) => schema == "checkpoint"
        ? new()
        {
            ["schemaVersion"] = "1.0", ["checkpointId"] = "cp-duration-precision-probe",
            ["subject"] = new JsonObject { ["ref"] = "agent:generated-planning-probe", ["version"] = "git:generated-probe" },
            ["lanes"] = new JsonArray(new JsonObject
            {
                ["lane"] = "quality", ["rule"] = new JsonObject { ["kind"] = "evidence-present", ["runs"] = 1 },
                ["runs"] = new JsonArray(), ["blocking"] = true, ["freshness"] = duration
            }),
            ["state"] = "planned", ["outcome"] = null
        }
        : new()
        {
            ["schemaVersion"] = "1.0", ["planId"] = "plan-duration-precision-probe",
            ["subject"] = new JsonObject { ["ref"] = "agent:generated-planning-probe", ["version"] = "git:generated-probe" },
            ["suites"] = new JsonArray(new JsonObject { ["ref"] = "suite:generated-planning-probe", ["version"] = "1" }),
            ["limits"] = new JsonObject { ["maxUsd"] = 0, ["timeout"] = duration },
            ["contentCapture"] = "off", ["isolation"] = "process", ["provider"] = "local", ["targetMode"] = "scripted"
        };
}

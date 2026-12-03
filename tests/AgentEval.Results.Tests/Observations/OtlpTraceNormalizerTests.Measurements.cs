// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Results.Observations;

namespace AgentEval.Results.Tests.Observations;

public sealed partial class OtlpTraceNormalizerTests
{
    [Fact]
    public void ContentPolicy_MeasurementAllowlist_IsVersionedAndPreservesInvalidAbsence()
    {
        var batch = Batch(Count("agenteval.cost.nano_usd", -1), Count("agenteval.turn.index", 0),
            Count("agenteval.time_to_first_token_ns", 9007199254740993), Text("agenteval.span.role", "GATEKEEPER"));
        var snapshot = new OtlpContentPolicy().Apply(batch);
        Assert.Equal("otlp-content/3", snapshot.Revision);
        Assert.Equal(1, snapshot.Removals.InvalidValues);
        var span = Assert.Single(new OtlpTraceNormalizer().Normalize(snapshot.Batch));
        Assert.Equal(OtlpFieldState.Invalid, span.Field("cost.nano_usd").State);
        Assert.Null(span.Field("cost.nano_usd").Value);
        Assert.Equal(new OtlpValue.Integer(0), span.Field("turn.index").Value);
        Assert.Equal(new OtlpValue.Integer(9007199254740993), span.Field("ttft.nanoseconds").Value);
        Assert.Equal(new OtlpValue.Text("GATEKEEPER"), span.Field("span.role").Value);
        Assert.Equal(new OtlpValue.Integer(-1), batch.Resources[0].Scopes[0].Spans[0].Attributes[0].Value);
    }

    [Theory]
    [InlineData("agenteval.cost.nano_usd", "cost.nano_usd", 0L)]
    [InlineData("agenteval.cost.nano_usd", "cost.nano_usd", 9007199254740993L)]
    [InlineData("agenteval.cost.nano_usd", "cost.nano_usd", long.MaxValue)]
    [InlineData("agenteval.turn.index", "turn.index", 0L)]
    [InlineData("agenteval.turn.index", "turn.index", 9007199254740993L)]
    [InlineData("agenteval.turn.index", "turn.index", long.MaxValue)]
    [InlineData("agenteval.time_to_first_token_ns", "ttft.nanoseconds", 0L)]
    [InlineData("agenteval.time_to_first_token_ns", "ttft.nanoseconds", 9007199254740993L)]
    [InlineData("agenteval.time_to_first_token_ns", "ttft.nanoseconds", long.MaxValue)]
    public void Normalize_AgentEvalMeasurement_PreservesExactReportedInteger(string attribute, string target, long value)
    {
        var span = Normalize(Count(attribute, value));
        var field = span.Field(target);
        Assert.Equal("otlp-normalization/3", span.MappingRevision);
        Assert.Equal(OtlpFieldState.Present, field.State);
        Assert.Equal(new OtlpValue.Integer(value), field.Value);
        var source = Assert.Single(field.Sources);
        Assert.Equal(attribute, source.Attribute);
        Assert.Equal("agenteval-trace-measurements/1", source.Profile);
        Assert.Equal(new OtlpValue.Integer(value), source.Value);
        Assert.Equal(OtlpFieldState.Missing, span.Field("tokens.total").State);
    }

    [Theory]
    [InlineData("agenteval.cost.nano_usd", "cost.nano_usd", false)]
    [InlineData("agenteval.cost.nano_usd", "cost.nano_usd", true)]
    [InlineData("agenteval.turn.index", "turn.index", false)]
    [InlineData("agenteval.turn.index", "turn.index", true)]
    [InlineData("agenteval.time_to_first_token_ns", "ttft.nanoseconds", false)]
    [InlineData("agenteval.time_to_first_token_ns", "ttft.nanoseconds", true)]
    public void Normalize_MeasurementNegativeOrWrongType_IsInvalidWithoutInventingZero(string attribute, string target, bool wrongType)
    {
        var field = Normalize(wrongType ? Text(attribute, "0") : Count(attribute, -1)).Field(target);
        Assert.Equal(OtlpFieldState.Invalid, field.State); Assert.Null(field.Value);
        var source = Assert.Single(field.Sources);
        Assert.Null(source.Value); Assert.Equal(wrongType ? "expected-integer" : "negative-count", source.Issue);
    }

    [Fact]
    public void Normalize_OnlyCostBasisOrUnrecognizedUsdValue_DoesNotInferMeasurements()
    {
        var span = Normalize(Text("agenteval.cost.basis", "price-table:synthetic-test"),
            new("agenteval.cost.usd", new OtlpValue.Real(.25)), Count("agenteval.trial", 3));
        Assert.Equal(new OtlpValue.Text("price-table:synthetic-test"), span.Field("cost.basis").Value);
        foreach (var name in new[] { "cost.nano_usd", "turn.index", "ttft.nanoseconds" })
            Assert.Equal(OtlpFieldState.Missing, span.Field(name).State);
        Assert.Equal(2, span.UnmappedSpanAttributeCount);
    }

    [Theory]
    [InlineData("EVALUATOR", OtlpFieldState.Present)]
    [InlineData("GATEKEEPER", OtlpFieldState.Conflict)]
    public void Normalize_ExplicitRoleAliases_RequireExactConsensus(string role, OtlpFieldState expected)
    {
        var field = Normalize(Text("agenteval.span.role", role), Text("openinference.span.kind", "EVALUATOR")).Field("span.role");
        Assert.Equal(expected, field.State); Assert.Equal(2, field.Sources.Length);
        Assert.Equal(expected == OtlpFieldState.Present ? new OtlpValue.Text("EVALUATOR") : null, field.Value);
    }

    [Fact]
    public void Normalize_RuntimeFinding_RetainsExplicitRoleAndDecisionProvenanceWithoutGrading()
    {
        var span = Normalize(Text("agenteval.span.role", "GATEKEEPER"),
            Text("agenteval.gatekeeper.action", "Block"), Text("agenteval.gatekeeper.stage", "tool"),
            Text("agenteval.gatekeeper.policy", "synthetic-policy"), Text("agenteval.gatekeeper.reference_id", "synthetic-finding"),
            Text("agenteval.gatekeeper.severity", "Routine"));
        foreach (var (name, value) in new[] { ("span.role", "GATEKEEPER"), ("runtime.action", "Block"),
            ("runtime.stage", "tool"), ("runtime.policy", "synthetic-policy"),
            ("runtime.reference_id", "synthetic-finding"), ("runtime.severity", "Routine") })
            Assert.Equal(new OtlpValue.Text(value), span.Field(name).Value);
        Assert.Equal(OtlpFieldState.Missing, span.Field("verdict").State);
        Assert.Equal(OtlpFieldState.Missing, span.Field("cost.nano_usd").State);
    }
}

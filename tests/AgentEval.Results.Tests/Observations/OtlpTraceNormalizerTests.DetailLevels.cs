// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Results.Observations;

namespace AgentEval.Results.Tests.Observations;

public sealed partial class OtlpTraceNormalizerTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(2L)]
    [InlineData(3L)]
    [InlineData(4L)]
    public void Normalize_DeclaredDetailLevel_PreservesZeroRangeAndIndependentSource(long level)
    {
        var field = Normalize(Count(OtlpSpanDetailLevels.AttributeName, level)).Field(OtlpSpanDetailLevels.FieldName);
        Assert.Equal(OtlpFieldState.Present, field.State); Assert.Equal(new OtlpValue.Integer(level), field.Value);
        var source = Assert.Single(field.Sources);
        Assert.Equal("span", source.Location); Assert.Equal(OtlpSpanDetailLevels.AttributeName, source.Attribute);
        Assert.Equal("agenteval-span-detail/1", source.Profile); Assert.Null(source.Issue);
        Assert.Equal(new OtlpValue.Integer(level), source.Value);
        var span = Normalize(Count(OtlpSpanDetailLevels.AttributeName, level));
        Assert.Equal("otlp-normalization/3", span.MappingRevision);
        foreach (var name in new[] { "span.role", "operation", "turn.index", "verdict" })
            Assert.Equal(OtlpFieldState.Missing, span.Field(name).State);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(5L)]
    [InlineData(long.MaxValue)]
    public void Normalize_DeclaredDetailLevelOutsideRange_IsInvalidWithoutSupplyingL0(long level)
    {
        var field = Normalize(Count(OtlpSpanDetailLevels.AttributeName, level)).Field(OtlpSpanDetailLevels.FieldName);
        Assert.Equal(OtlpFieldState.Invalid, field.State); Assert.Null(field.Value);
        var source = Assert.Single(field.Sources); Assert.Equal("out-of-range", source.Issue); Assert.Null(source.Value);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(5L)]
    [InlineData(long.MaxValue)]
    public void ContentPolicy_DeclaredDetailLevelOutsideRange_PreservesInvalidMarkerWithoutRetainingValue(long level)
    {
        var original = Batch(Count(OtlpSpanDetailLevels.AttributeName, level));
        var snapshot = new OtlpContentPolicy().Apply(original);
        Assert.Equal(1, snapshot.Removals.InvalidValues);
        Assert.IsType<OtlpValue.Empty>(snapshot.Batch.Resources[0].Scopes[0].Spans[0].Attributes.Single().Value);
        var field = Assert.Single(new OtlpTraceNormalizer().Normalize(snapshot.Batch)).Field(OtlpSpanDetailLevels.FieldName);
        Assert.Equal(OtlpFieldState.Invalid, field.State); Assert.Null(field.Value);
        Assert.Equal(new OtlpValue.Integer(level), original.Resources[0].Scopes[0].Spans[0].Attributes.Single().Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContentPolicy_DetailLevelCaptureModes_RetainValidStructureAndInvalidState(bool capture)
    {
        var original = Batch(Count(OtlpSpanDetailLevels.AttributeName, 0));
        var snapshot = new OtlpContentPolicy().Apply(original, capture ? OtlpContentCapture.On : OtlpContentCapture.Off);
        Assert.Equal("otlp-content/3", snapshot.Revision);
        Assert.Equal(new OtlpValue.Integer(0), Assert.Single(new OtlpTraceNormalizer().Normalize(snapshot.Batch)).Field(OtlpSpanDetailLevels.FieldName).Value);
        var invalid = Batch(Text(OtlpSpanDetailLevels.AttributeName, "private-not-a-level"));
        var filtered = new OtlpContentPolicy().Apply(invalid, capture ? OtlpContentCapture.On : OtlpContentCapture.Off);
        var field = Assert.Single(new OtlpTraceNormalizer().Normalize(filtered.Batch)).Field(OtlpSpanDetailLevels.FieldName);
        Assert.Equal(OtlpFieldState.Invalid, field.State); Assert.Null(field.Value); Assert.Null(Assert.Single(field.Sources).Value);
        Assert.Equal(capture ? 0 : 1, filtered.Removals.InvalidValues);
        if (!capture) Assert.IsType<OtlpValue.Empty>(filtered.Batch.Resources[0].Scopes[0].Spans[0].Attributes.Single().Value);
        Assert.Equal(new OtlpValue.Text("private-not-a-level"), invalid.Resources[0].Scopes[0].Spans[0].Attributes.Single().Value);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("Operation")]
    [InlineData("")]
    public void Normalize_DeclaredDetailLevelString_IsInvalidWithoutParsingLabels(string value)
    {
        var field = Normalize(Text(OtlpSpanDetailLevels.AttributeName, value)).Field(OtlpSpanDetailLevels.FieldName);
        Assert.Equal(OtlpFieldState.Invalid, field.State); Assert.Null(field.Value);
        Assert.Equal("expected-integer", Assert.Single(field.Sources).Issue);
    }

    [Fact]
    public void Normalize_DeclaredDetailLevelAbsent_DoesNotInferFromCategoryNameTurnOrParent()
    {
        var batch = Batch(Count(OtlpSpanDetailLevels.AttributeName, 0)); var resource = batch.Resources[0]; var scope = resource.Scopes[0]; var parent = scope.Spans[0];
        var child = parent with { SpanId = "fedcba9876543210", ParentSpanId = parent.SpanId, Name = "L4 database query", Attributes = [
            Text("gen_ai.operation.name", "execute_tool"), Text("agenteval.span.role", "AGENT"), Count("agenteval.turn.index", 0), Text("db.system", "sqlite")] };
        var normalized = new OtlpTraceNormalizer().Normalize(batch with { Resources = [resource with { Scopes = [scope with { Spans = [parent, child] }] }] });
        Assert.Equal(new OtlpValue.Integer(0), normalized[0].Field(OtlpSpanDetailLevels.FieldName).Value);
        Assert.Equal(OtlpFieldState.Missing, normalized[1].Field(OtlpSpanDetailLevels.FieldName).State);
        Assert.Empty(normalized[1].Field(OtlpSpanDetailLevels.FieldName).Sources);
    }

    [Fact]
    public void Normalize_DeclaredDetailLevelInResourceOrScope_DoesNotInheritToSpans()
    {
        var batch = Batch(); var resource = batch.Resources[0]; var scope = resource.Scopes[0];
        batch = batch with { Resources = [resource with { Resource = resource.Resource! with { Attributes = [Count(OtlpSpanDetailLevels.AttributeName, 0)] },
            Scopes = [scope with { Scope = scope.Scope! with { Attributes = [Count(OtlpSpanDetailLevels.AttributeName, 4)] } }] }] };
        Assert.Equal(OtlpFieldState.Missing, Assert.Single(new OtlpTraceNormalizer().Normalize(batch)).Field(OtlpSpanDetailLevels.FieldName).State);
    }

    [Fact]
    public void Normalize_DuplicateDeclaredDetailLevel_RefusesRatherThanChoosingOne()
    {
        Assert.Equal("malformed", Assert.Throws<OtlpIngestionException>(() => Normalize(
            Count(OtlpSpanDetailLevels.AttributeName, 0), Count(OtlpSpanDetailLevels.AttributeName, 4))).Code);
    }
}

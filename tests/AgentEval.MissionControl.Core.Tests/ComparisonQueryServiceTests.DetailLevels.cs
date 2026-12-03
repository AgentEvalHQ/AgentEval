// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json.Nodes;
using AgentEval.Results.Observations;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(2L)]
    [InlineData(3L)]
    [InlineData(4L)]
    [InlineData(5L)]
    [InlineData(-1L)]
    public void Trace_DeclaredDetailLevel_PreservesExactSourcesRawBytesAndSealedQueryBinding(long level)
    {
        // Explicitly synthetic writer/query protocol check; no actual producer claim.
        var messages = TraceMessages();
        var value = level.ToString(CultureInfo.InvariantCulture);
        messages[0]["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![1]!["attributes"]!.AsArray()
            .Add(new JsonObject { ["key"] = OtlpSpanDetailLevels.AttributeName, ["value"] = new JsonObject { ["intValue"] = value } });
        var run = WriteTrace("detail-level-" + value, messages);
        var paths = Directory.GetFiles(run.Directory, "*", SearchOption.AllDirectories);
        var originalBytes = paths.ToDictionary(path => path, File.ReadAllBytes);
        var report = Traces().Read(new(run.Id, ViewAt, run.ResultId)).Data!;
        var span = report.Recording.Spans.Single(s => s.Reference.SpanId == ChildSpan);
        var field = span.Field(OtlpSpanDetailLevels.FieldName);
        var valid = level is >= 0 and <= 4;
        Assert.Equal(valid ? OtlpFieldState.Present : OtlpFieldState.Invalid, field.State);
        Assert.Equal(valid ? value : null, field.IntegerValue);
        var source = Assert.Single(field.Sources);
        Assert.Equal("span", source.Location); Assert.Equal(OtlpSpanDetailLevels.AttributeName, source.Attribute);
        Assert.Equal(OtlpSpanDetailLevels.Profile, source.Profile);
        Assert.Equal(valid ? null : "out-of-range", source.Issue);
        Assert.Equal(valid ? value : null, source.IntegerValue);
        Assert.Equal("otlp-normalization/3", span.MappingRevision);
        Assert.Equal(OtlpFieldState.Missing, report.Recording.Spans.Single(s => s.Reference.SpanId == RootSpan).Field(OtlpSpanDetailLevels.FieldName).State);
        Assert.Equal(value, span.RawSpan.GetProperty("attributes").EnumerateArray()
            .Single(a => a.GetProperty("key").GetString() == OtlpSpanDetailLevels.AttributeName)
            .GetProperty("value").GetProperty("intValue").GetString());
        var jsonSpan = QueryReportJson.Encode(report)["recording"]!["spans"]!.AsArray()
            .Single(s => s!["reference"]!["spanId"]!.GetValue<string>() == ChildSpan)!;
        var jsonField = jsonSpan["fields"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == OtlpSpanDetailLevels.FieldName)!;
        Assert.Equal(valid ? "present" : "invalid", jsonField["state"]!.GetValue<string>());
        Assert.Equal(valid ? value : null, jsonField["integerValue"]?.GetValue<string>());
        Assert.Equal(OtlpSpanDetailLevels.Profile, jsonField["sources"]![0]!["profile"]!.GetValue<string>());
        var repeat = Traces().Read(new(run.Id, ViewAt, run.ResultId, report.Binding)).Data!;
        Assert.Equal(QueryReportJson.Digest(report), QueryReportJson.Digest(repeat));
        foreach (var (path, bytes) in originalBytes) Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void Trace_UndeclaredDetailLevel_RetainsMissingRatherThanInferringFromAgentOrToolNames()
    {
        var run = WriteTrace("no-detail-level");
        var report = Traces().Read(new(run.Id, ViewAt)).Data!;
        Assert.All(report.Recording.Spans, span => {
            Assert.Equal(OtlpFieldState.Missing, span.Field(OtlpSpanDetailLevels.FieldName).State);
            Assert.Null(span.Field(OtlpSpanDetailLevels.FieldName).IntegerValue);
        });
    }
}

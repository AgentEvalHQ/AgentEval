// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json.Nodes;
using AgentEval.Results.Observations;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    [Fact]
    public void Trace_ExplicitMeasurementProfile_RetainsExactUnitsSourcesRawAndSeal()
    {
        // Synthetic writer/query protocol regression; no provider or actual billing claim.
        var messages = TraceMessages();
        var attributes = messages[0]["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![1]!["attributes"]!.AsArray();
        foreach (var (key, value) in new[] { ("agenteval.cost.nano_usd", "9007199254740993"),
            ("agenteval.turn.index", "0"), ("agenteval.time_to_first_token_ns", "123456789") })
            attributes.Add(new JsonObject { ["key"] = key, ["value"] = new JsonObject { ["intValue"] = value } });
        foreach (var (key, value) in new[] { ("agenteval.span.role", "GATEKEEPER"),
            ("agenteval.gatekeeper.action", "Block"), ("agenteval.gatekeeper.policy", "synthetic-policy"),
            ("agenteval.cost.basis", "reported:synthetic-protocol") })
            attributes.Add(new JsonObject { ["key"] = key, ["value"] = new JsonObject { ["stringValue"] = value } });
        var run = WriteTrace("measurement-profile", messages);
        var seal = File.ReadAllBytes(Path.Combine(run.Directory, "seal.json"));
        var report = Traces().Read(new(run.Id, ViewAt, run.ResultId)).Data!;
        var span = report.Recording.Spans.Single(s => s.Reference.SpanId == ChildSpan);
        Assert.Equal(OtlpTraceNormalizer.Revision, span.MappingRevision);
        foreach (var (name, value) in new[] { ("cost.nano_usd", "9007199254740993"), ("turn.index", "0"), ("ttft.nanoseconds", "123456789") })
        {
            var field = span.Field(name); Assert.Equal(OtlpFieldState.Present, field.State);
            Assert.Equal(value, field.IntegerValue); Assert.Equal(value, Assert.Single(field.Sources).IntegerValue);
            Assert.Equal("agenteval-trace-measurements/1", Assert.Single(field.Sources).Profile);
        }
        Assert.Equal("GATEKEEPER", span.Field("span.role").TextValue);
        Assert.Equal("Block", span.Field("runtime.action").TextValue);
        Assert.Equal(OtlpFieldState.Conflict, span.Field("tokens.output").State);
        Assert.Equal("123456789", span.RawSpan.GetProperty("attributes").EnumerateArray()
            .Single(a => a.GetProperty("key").GetString() == "agenteval.time_to_first_token_ns").GetProperty("value").GetProperty("intValue").GetString());
        Assert.Equal(seal, File.ReadAllBytes(Path.Combine(run.Directory, "seal.json")));
    }
}

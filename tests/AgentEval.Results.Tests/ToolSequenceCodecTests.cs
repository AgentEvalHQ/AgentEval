// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Results.ToolSequences;
using AgentEval.Results.Writing;

namespace AgentEval.Results.Tests;

public sealed class ToolSequenceCodecTests
{
    private static AefToolSequenceCall Call(string id, string name, int order) => new(id, name, order, true, false, "{}", "null");
    private static AefToolSequenceDocument Example() => new("exact-order", ["read", "read", "double"], [Call("one", "read", 1), Call("two", "read", 2), Call("three", "double", 3)]);

    [Theory]
    [InlineData("exact-order")]
    [InlineData("ordered-subsequence")]
    public void WriteRead_RepeatedNamesAndExactIds_PreservesIndependentOccurrencesAndNullResult(string match)
    {
        var input = Example() with { Match = match };
        var decoded = AefToolSequenceCodec.Read(AefToolSequenceCodec.Write(input));
        Assert.Equal(input.Expected, decoded.Expected); Assert.Equal(match, decoded.Match);
        Assert.Equal(new[] { "one", "two", "three" }, decoded.Observed!.Select(c => c.CallId));
        Assert.All(decoded.Observed!, c => { Assert.True(c.ResultObserved); Assert.Equal("null", c.ResultJson); Assert.False(c.ErrorReported); });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteRead_UnknownVersusEmptyObserved_RetainsAbsence(bool recorded)
    {
        var input = new AefToolSequenceDocument("exact-order", [], recorded ? [] : null);
        var actual = AefToolSequenceCodec.Read(AefToolSequenceCodec.Write(input));
        if (recorded) Assert.Empty(actual.Observed!); else Assert.Null(actual.Observed);
    }

    [Fact]
    public void WriteRead_PartialApprovalCapture_PreservesOmissionAndUncompletedCall()
    {
        var input = new AefToolSequenceDocument("ordered-subsequence", ["write"], [new("call", "write", 2, false, false, ApprovalState: "pending")], OmittedObservedCalls: 1);
        var output = AefToolSequenceCodec.Read(AefToolSequenceCodec.Write(input));
        Assert.Equal(1, output.OmittedObservedCalls); Assert.False(output.Observed![0].ResultObserved); Assert.Null(output.Observed[0].ResultJson);
    }

    [Theory]
    [InlineData("duplicate-id")]
    [InlineData("duplicate-order")]
    [InlineData("zero-order")]
    [InlineData("gap-order")]
    [InlineData("empty-name")]
    [InlineData("large-name")]
    [InlineData("invalid-json")]
    [InlineData("large-json")]
    [InlineData("invalid-span")]
    [InlineData("invalid-mode")]
    [InlineData("negative-omission")]
    public void Write_InvalidIdentityOrderingContentOrPolicy_Refuses(string kind)
    {
        var source = Example(); var calls = source.Observed!.ToArray();
        switch (kind)
        {
            case "duplicate-id": calls[1] = calls[1] with { CallId = "one" }; break;
            case "duplicate-order": calls[1] = calls[1] with { Order = 1 }; break;
            case "zero-order": calls[0] = calls[0] with { Order = 0 }; break;
            case "gap-order": calls[2] = calls[2] with { Order = 4 }; break;
            case "empty-name": calls[0] = calls[0] with { Name = "" }; break;
            case "large-name": calls[0] = calls[0] with { Name = new string('x', 257) }; break;
            case "invalid-json": calls[0] = calls[0] with { ArgumentsJson = "{" }; break;
            case "large-json": calls[0] = calls[0] with { ResultJson = "\"" + new string('x', 8192) + "\"" }; break;
            case "invalid-span": calls[0] = calls[0] with { Span = new("wrong", "wrong") }; break;
            case "invalid-mode": source = source with { Match = "unordered" }; break;
            case "negative-omission": source = source with { OmittedObservedCalls = -1 }; break;
        }
        var error = Assert.Throws<AefInputException>(() => AefToolSequenceCodec.Write(source with { Observed = calls }));
        Assert.Contains("Expected:", error.Message); Assert.Contains("Actual:", error.Message); Assert.Contains("Suggestions:", error.Message); Assert.Contains("Because:", error.Message);
    }

    [Fact]
    public void Read_ExplicitSpanAndDifferentNumberNotation_PreservesExactIdentity()
    {
        var span = new AefTraceLink("4bf92f3577b34da6a3ce929d0e0e4736", "00f067aa0ba902b7"); // DevSkim: ignore DS173237 — W3C Trace Context example id
        var document = new AefToolSequenceDocument("exact-order", ["read"], [Call("id", "read", 1) with { Span = span }]);
        var bytes = AefToolSequenceCodec.Write(document); var json = Encoding.UTF8.GetString(bytes).Replace("\"version\":1,", "\"version\":1.0,", StringComparison.Ordinal);
        Assert.Contains("\"version\":1.0,", json);
        Assert.Equal(span, AefToolSequenceCodec.Read(Encoding.UTF8.GetBytes(json)).Observed![0].Span);
    }

    [Fact]
    public void Read_UnknownVersion_DoesNotGuess()
    {
        var value = JsonNode.Parse(AefToolSequenceCodec.Write(Example()))!.AsObject(); value["version"] = 2;
        Assert.Throws<NotSupportedException>(() => AefToolSequenceCodec.Read(Encoding.UTF8.GetBytes(value.ToJsonString())));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Write_OccurrenceAndAggregateByteBudgets_RefusesWithoutTruncation(bool occurrences)
    {
        var input = occurrences
            ? new AefToolSequenceDocument("exact-order", Enumerable.Repeat("read", 257).ToArray(), [])
            : new AefToolSequenceDocument("exact-order", [], Enumerable.Range(1, 16).Select(i => Call(i.ToString(), "read", i) with { ResultJson = "\"" + new string('x', 5000) + "\"" }).ToArray());
        Assert.Throws<AefInputException>(() => AefToolSequenceCodec.Write(input));
    }
}

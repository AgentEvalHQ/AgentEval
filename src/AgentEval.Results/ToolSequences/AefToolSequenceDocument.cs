// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Results.Json;
using AgentEval.Results.Writing;

namespace AgentEval.Results.ToolSequences;

/// <summary>One producer-recorded call. A paired result and reported exception are independent observations, not an evaluation verdict.</summary>
/// <param name="CallId">Exact producer call identifier.</param>
/// <param name="Name">Exact tool/function name; comparisons use ordinal equality.</param>
/// <param name="Order">Positive recorded chronological order.</param>
/// <param name="ResultObserved">Whether the producer observed a paired result, including a null/void result.</param>
/// <param name="ErrorReported">Whether the recorder reported an exception; false does not mean that a business operation succeeded.</param>
/// <param name="ArgumentsJson">Captured JSON arguments, or null when not recorded.</param>
/// <param name="ResultJson">Captured JSON result, or null when not recorded. The JSON text "null" is distinct.</param>
/// <param name="ApprovalState">Producer-reported approval state, if captured.</param>
/// <param name="ExecutorId">Producer-reported executor, if captured.</param>
/// <param name="Span">Optional explicit supporting trace/span reference; resolution requires the verified recording query.</param>
public sealed record AefToolSequenceCall(string CallId, string Name, int Order, bool ResultObserved, bool ErrorReported,
    string? ArgumentsJson = null, string? ResultJson = null, string? ApprovalState = null, string? ExecutorId = null, AefTraceLink? Span = null);

/// <summary>An explicit expected sequence and independently observed calls, carried in captured result evidence.</summary>
/// <param name="Match">exact-order or ordered-subsequence; neither mode supplies a new evaluation verdict.</param>
/// <param name="Expected">Declared occurrences, including repetitions. An empty list explicitly expects no calls.</param>
/// <param name="Observed">Recorded calls; null means not recorded, while an empty list means recorded zero.</param>
/// <param name="Source">Producer provenance, not proof that it ran.</param>
/// <param name="OmittedObservedCalls">Known omitted calls, such as dropped approval requests. Nonzero prevents complete alignment.</param>
public sealed record AefToolSequenceDocument(string Match, IReadOnlyList<string> Expected, IReadOnlyList<AefToolSequenceCall>? Observed,
    string Source = "producer-recorded", int OmittedObservedCalls = 0);

/// <summary>Bounded AgentEval producer extension codec; this is not an AEF core schema or a new grading algorithm.</summary>
public static class AefToolSequenceCodec
{
    /// <summary>Result extension naming the exact result-cited document evidence.</summary>
    public const string Extension = "agenteval.toolSequence";
    /// <summary>Maximum expected and observed occurrences, independently.</summary>
    public const int MaxCalls = 256;
    /// <summary>Maximum encoded document, shared with the result content preview item budget.</summary>
    public const int MaxBytes = 64 * 1024;
    private const int MaxJsonValueBytes = 8 * 1024;

    /// <summary>Serializes a validated snapshot. Overflow and ambiguous identity/order refuse instead of truncating.</summary>
    public static byte[] Write(AefToolSequenceDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Expected is null || document.Expected.Count > MaxCalls || document.Observed?.Count > MaxCalls) throw Invalid("occurrence limit or absent expected declaration");
        var expected = new JsonArray();
        for (var i = 0; i < document.Expected.Count; i++) expected.Add(document.Expected[i]);
        JsonArray? observed = null;
        if (document.Observed is not null)
        {
            observed = [];
            for (var i = 0; i < document.Observed.Count; i++)
            {
                var call = document.Observed[i] ?? throw Invalid("null observed call");
                observed.Add(new JsonObject
                {
                    ["callId"] = call.CallId, ["name"] = call.Name, ["order"] = call.Order,
                    ["resultObserved"] = call.ResultObserved, ["errorReported"] = call.ErrorReported,
                    ["argumentsJson"] = call.ArgumentsJson, ["resultJson"] = call.ResultJson,
                    ["approvalState"] = call.ApprovalState, ["executorId"] = call.ExecutorId,
                    ["span"] = call.Span?.ToJson(),
                });
            }
        }
        var json = new JsonObject
        {
            ["version"] = 1, ["match"] = document.Match, ["nameComparison"] = "ordinal", ["source"] = document.Source,
            ["expected"] = expected, ["observed"] = observed,
            ["omittedObservedCalls"] = document.Observed is null ? null : JsonValue.Create(document.OmittedObservedCalls),
        };
        // Validate field sizes before encoding; a caller cannot allocate an unbounded result through one long string.
        _ = Parse(json);
        var bytes = AefJsonWriter.Line(json);
        if (bytes.Length > MaxBytes) throw Invalid("encoded byte budget exceeded");
        return bytes;
    }

    /// <summary>Reads a detached validated document with immutable occurrence lists. Unknown versions are unsupported, never guessed.</summary>
    public static AefToolSequenceDocument Read(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw Invalid("encoded byte budget exceeded");
        return Parse(AefJsonReader.ParseDocument(bytes.Span, MaxBytes));
    }

    private static AefToolSequenceDocument Parse(JsonObject json)
    {
        if (Number(json["version"]) != 1) throw new NotSupportedException(Message("unsupported tool-sequence version"));
        var match = Text(json["match"], 64);
        if (match is not ("exact-order" or "ordered-subsequence") || Text(json["nameComparison"], 64) != "ordinal") throw Invalid("unsupported matching semantics");
        var source = Text(json["source"], 256);
        if (json["expected"] is not JsonArray expected || expected.Count > MaxCalls) throw Invalid("expected occurrence limit or type");
        var names = expected.Select(x => Text(x, 256)).ToArray();
        if (json["observed"] is null)
        {
            if (!json.ContainsKey("observed") || json["omittedObservedCalls"] is not null) throw Invalid("unknown observation cannot declare an omitted count");
            return new(match, Array.AsReadOnly(names), null, source);
        }
        if (json["observed"] is not JsonArray observed || observed.Count > MaxCalls) throw Invalid("observed occurrence limit or type");
        var omitted = Number(json["omittedObservedCalls"]);
        if (omitted is < 0 or > 1_000_000) throw Invalid("omitted call count outside bounds");
        var calls = new List<AefToolSequenceCall>(); var ids = new HashSet<string>(StringComparer.Ordinal); var orders = new HashSet<int>();
        foreach (var node in observed)
        {
            if (node is not JsonObject item) throw Invalid("observed call type");
            var id = Text(item["callId"], 1024); var name = Text(item["name"], 256); var order = Number(item["order"]);
            if (!ids.Add(id) || order < 1 || !orders.Add(order)) throw Invalid("duplicate call identity or invalid chronological order");
            var arguments = JsonText(item["argumentsJson"]); var result = JsonText(item["resultJson"]);
            AefTraceLink? span = null;
            if (item["span"] is not null)
            {
                if (item["span"] is not JsonObject link) throw Invalid("span reference type");
                var trace = Text(link["traceId"], 32); var spanId = Optional(link["spanId"], 16);
                if (!Hex(trace, 32) || spanId is not null && !Hex(spanId, 16)) throw Invalid("span reference identity");
                span = new(trace, spanId);
            }
            calls.Add(new(id, name, order, Boolean(item["resultObserved"]), Boolean(item["errorReported"]), arguments, result,
                Optional(item["approvalState"], 256), Optional(item["executorId"], 1024), span));
        }
        calls.Sort((a, b) => a.Order.CompareTo(b.Order));
        if (omitted == 0 && calls.Where((c, i) => c.Order != i + 1).Any()) throw Invalid("complete capture requires contiguous one-based order");
        return new(match, Array.AsReadOnly(names), calls.AsReadOnly(), source, omitted);
    }

    private static bool Hex(string value, int length) => value.Length == length && value.All(char.IsAsciiHexDigitLower);
    private static int Number(JsonNode? value)
    {
        if (value is JsonValue v)
        {
            if (v.TryGetValue<int>(out var integer)) return integer;
            if (v.TryGetValue<double>(out var number) && double.IsFinite(number) && number >= int.MinValue && number <= int.MaxValue && number == Math.Truncate(number)) return (int)number;
        }
        throw Invalid("integer field missing or invalid");
    }
    private static bool Boolean(JsonNode? value) => value is JsonValue v && v.TryGetValue<bool>(out var b) ? b : throw Invalid("boolean field missing or invalid");
    private static string? Optional(JsonNode? value, int max) => value is null ? null : Text(value, max);
    private static string Text(JsonNode? value, int max)
    {
        if (value is not JsonValue v || !v.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text) || text.Length > max || text.Any(char.IsControl)) throw Invalid("bounded identifier/text field missing or invalid");
        return text;
    }
    private static string? JsonText(JsonNode? value)
    {
        if (value is null) return null;
        if (value is not JsonValue v || !v.TryGetValue<string>(out var text) || Encoding.UTF8.GetByteCount(text) > MaxJsonValueBytes) throw Invalid("captured JSON value budget or type");
        try { using var json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 }); }
        catch (JsonException) { throw Invalid("captured JSON is invalid or too deep"); }
        return text;
    }
    private static AefInputException Invalid(string actual) => new(Message(actual));
    private static string Message(string actual) => $"Expected: bounded version-1 captured tool sequence with exact identity/order. Actual: {actual}. Suggestions: retain the original evidence and correct the explicit producer declaration. Because: a missing or ambiguous sequence cannot become a successful alignment.";
}

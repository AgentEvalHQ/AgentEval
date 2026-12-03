// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentEval.MissionControl.Core;

/// <summary>Deterministic query-report JSON shared by command-line/native snapshot expectations, independent of AEF wire schemas.</summary>
public static class QueryReportJson
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    /// <summary>Returns detached report JSON; suite identities expose content-free metadata rather than definition contents.</summary>
    public static JsonNode Encode(object data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data is VerifiedSuiteEvidence suite)
        {
            var identity = suite.Identity.ToJson(); identity["contentDigest"] = identity["suiteDigest"]?.DeepClone(); identity.Remove("suiteDigest");
            return new JsonObject { ["sourceId"] = suite.SourceId, ["indexInstanceId"] = suite.IndexInstanceId, ["indexGeneration"] = suite.IndexGeneration, ["identity"] = identity };
        }
        return JsonSerializer.SerializeToNode(data, Options)!;
    }
    /// <summary>SHA-256 of query-report-json/1: sorted ordinal object keys, preserved array order and exact serializer values.</summary>
    /// <remarks>This is a report expectation, not an AEF/JCS signature or an assertion that evidence is current/trusted.</remarks>
    public static string Digest(object data)
    {
        var json = Sort(Encode(data)).ToJsonString(Options);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("query-report-json/1\n" + json))).ToLowerInvariant();
    }
    private static JsonNode Sort(JsonNode node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new KeyValuePair<string, JsonNode?>(p.Key, p.Value is null ? null : Sort(p.Value)))),
        JsonArray array => new JsonArray(array.Select(n => n is null ? null : Sort(n)).ToArray()),
        _ => node.DeepClone()
    };
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using AgentEval.Results.Observations;

namespace AgentEval.Indexing.Tests;

public sealed class ObservationIndexTests : IDisposable
{
    [Fact]
    public void Import_MeasurementProfile_DefaultOffCapturePreservesUnitsThroughStoreAndSqlite()
    {
        // Synthetic ingest/storage boundary, not provider usage or a billing receipt.
        var original = Batch(); var resource = original.Resources[0]; var scope = resource.Scopes[0];
        var span = scope.Spans[0] with { Attributes = [.. scope.Spans[0].Attributes,
            new("agenteval.cost.nano_usd", new OtlpValue.Integer(9007199254740993)),
            new("agenteval.turn.index", new OtlpValue.Integer(0)),
            new("agenteval.time_to_first_token_ns", new OtlpValue.Integer(long.MaxValue)),
            new("agenteval.span.role", new OtlpValue.Text("GATEKEEPER"))] };
        var batch = original with { Resources = [resource with { Scopes = [scope with { Spans = [span] }] }] };
        using var store = Store(); store.Accept(batch);
        using var writer = Writer();
        Assert.True(new OtlpObservationIndexer(writer).Import("measurements", store).Complete);
        using var connection = SqliteEvidenceIndexSchema.Open(Database, 1);
        using var command = connection.CreateCommand();
        foreach (var (field, value) in new[] { ("cost.nano_usd", 9007199254740993L), ("turn.index", 0L), ("ttft.nanoseconds", long.MaxValue) })
        {
            command.CommandText = "SELECT integer_value FROM observed_fields WHERE field_name=$field";
            command.Parameters.Clear(); command.Parameters.AddWithValue("$field", field);
            Assert.Equal(value, command.ExecuteScalar());
        }
        command.CommandText = "SELECT text_value FROM observed_fields WHERE field_name='span.role'";
        command.Parameters.Clear(); Assert.Equal("GATEKEEPER", command.ExecuteScalar());
        command.CommandText = "SELECT count(*) FROM evaluation_runs";
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(2L)]
    [InlineData(3L)]
    [InlineData(4L)]
    [InlineData(5L)]
    [InlineData(-1L)]
    public void Import_DeclaredDetailLevel_DefaultOffStoreAndIndexPreserveTypedStateAndSource(long level)
    {
        // Synthetic ingest/storage check; no actual producer or evaluation acceptance claim.
        var original = Batch(); var resource = original.Resources[0]; var scope = resource.Scopes[0];
        var span = scope.Spans[0] with { Attributes = [.. scope.Spans[0].Attributes,
            new(OtlpSpanDetailLevels.AttributeName, new OtlpValue.Integer(level))] };
        var batch = original with { Resources = [resource with { Scopes = [scope with { Spans = [span] }] }] };
        var valid = level is >= 0 and <= 4;
        using var store = Store();
        var receipt = store.Accept(batch);
        var record = store.Read(receipt.Id);
        Assert.Equal("otlp-content/3", record.Content.Revision);
        var storedSpan = Assert.Single(Assert.Single(record.Sessions).Members).Span;
        Assert.Equal("otlp-normalization/3", storedSpan.MappingRevision);
        var field = storedSpan.Field(OtlpSpanDetailLevels.FieldName);
        Assert.Equal(valid ? OtlpFieldState.Present : OtlpFieldState.Invalid, field.State);
        Assert.Equal(valid ? new OtlpValue.Integer(level) : null, field.Value);
        Assert.Equal(OtlpSpanDetailLevels.Profile, Assert.Single(field.Sources).Profile);
        Assert.Equal(new OtlpValue.Integer(level), span.Attributes.Single(a => a.Key == OtlpSpanDetailLevels.AttributeName).Value);
        Assert.Equal(valid ? 0 : 1, record.Content.Removals.InvalidValues);
        var recordPath = Path.Combine(_root, "observations", "records", receipt.Id + ".json");
        var bytes = File.ReadAllBytes(recordPath);
        using var writer = Writer();
        var indexer = new OtlpObservationIndexer(writer);
        Assert.True(indexer.Import("detail-levels", store).Complete);
        var repeat = indexer.Import("detail-levels", store);
        Assert.True(repeat.Complete); Assert.Equal(1, repeat.Unchanged); Assert.Equal(0, repeat.Changed);
        using var connection = SqliteEvidenceIndexSchema.Open(Database, 1);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state,integer_value,sources_json FROM observed_fields WHERE field_name='detail.level'";
        using (var reader = command.ExecuteReader())
        {
            Assert.True(reader.Read()); Assert.Equal(valid ? "Present" : "Invalid", reader.GetString(0));
            if (valid) Assert.Equal(level, reader.GetInt64(1)); else Assert.True(reader.IsDBNull(1));
            using var sources = JsonDocument.Parse(reader.GetString(2));
            var source = Assert.Single(sources.RootElement.EnumerateArray());
            Assert.Equal("span", source.GetProperty("Location").GetString());
            Assert.Equal(OtlpSpanDetailLevels.AttributeName, source.GetProperty("Attribute").GetString());
            Assert.Equal(OtlpSpanDetailLevels.Profile, source.GetProperty("Profile").GetString());
            if (valid) Assert.Equal(level, source.GetProperty("Integer").GetInt64());
            else Assert.Equal(JsonValueKind.Null, source.GetProperty("Integer").ValueKind);
            Assert.False(reader.Read());
        }
        command.CommandText = "SELECT count(*) FROM evaluation_runs";
        Assert.Equal(0L, command.ExecuteScalar());
        Assert.Equal(bytes, File.ReadAllBytes(recordPath));
    }

    [Theory]
    [InlineData("off", "31332d5a23ec5848320d7fa5ae39a9193b3e9d83c67f7f4c404d81a674a1574c")] // DevSkim: ignore DS173237 — expected fixture file digest
    [InlineData("on", "58891c500b5e88822e6f2393fe7b2654edf4489eeb3bec44cea846311ee81b1f")] // DevSkim: ignore DS173237 — expected fixture file digest
    public void Import_OriginalV2Observation_DoesNotBackfillDetailLevelOrRelabelStoredProvenance(string capture, string hash)
    {
        // Actual persisted bytes produced by the prior library; synthetic telemetry, not provider evidence.
        using var stream = typeof(ObservationIndexTests).Assembly.GetManifestResourceStream(
            "AgentEval.Indexing.Tests.Fixtures.OtlpV2." + capture + ".json")!;
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        var root = Path.Combine(_root, "observations");
        Directory.CreateDirectory(Path.Combine(root, "records"));
        File.WriteAllBytes(Path.Combine(root, ".observations-version"), "1\n"u8.ToArray());
        var id = "batch-" + hash; var path = Path.Combine(root, "records", id + ".json");
        File.WriteAllBytes(path, bytes);
        using var store = Store(); var record = store.Read(id);
        Assert.Equal("otlp-content/2", record.Content.Revision);
        var span = Assert.Single(Assert.Single(record.Sessions).Members).Span;
        Assert.Equal("otlp-normalization/2", span.MappingRevision);
        Assert.Equal(OtlpFieldState.Missing, span.Field(OtlpSpanDetailLevels.FieldName).State);
        var attributes = record.Content.Batch.Resources[0].Scopes[0].Spans[0].Attributes;
        Assert.Equal(capture == "on", attributes.Any(a => a.Key == OtlpSpanDetailLevels.AttributeName));
        using var writer = Writer();
        var indexer = new OtlpObservationIndexer(writer);
        Assert.True(indexer.Import("legacy", store).Complete);
        Assert.Equal(1, indexer.Import("legacy", store).Unchanged);
        using var connection = SqliteEvidenceIndexSchema.Open(Database, 1);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT content_revision FROM observation_batches";
        Assert.Equal("otlp-content/2", command.ExecuteScalar());
        command.CommandText = "SELECT mapping_revision FROM observed_spans";
        Assert.Equal("otlp-normalization/2", command.ExecuteScalar());
        command.CommandText = "SELECT count(*) FROM observed_fields WHERE field_name='detail.level'";
        Assert.Equal(0L, command.ExecuteScalar());
        command.CommandText = "SELECT count(*) FROM evaluation_runs";
        Assert.Equal(0L, command.ExecuteScalar());
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    private const string TestTraceId = "0123456789abcdef0123456789abcdef"; // DevSkim: ignore DS173237 - synthetic OTLP trace identity, not a credential

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ae-observation-index-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "index.sqlite");
    private OtlpObservationStore Store() => new(new() { Root = Path.Combine(_root, "observations"), Source = "receiver" },
        new OtlpContentPolicy(), new OtlpSessionGrouper(new OtlpTraceNormalizer()));
    private SqliteEvidenceIndexWriter Writer() => new(new() { DatabasePath = Database }, new SqliteEvidenceIndexSchema());
    private static OtlpTraceBatch Batch(string span = "0123456789abcdef") => new OtlpJsonTraceDecoder().Decode(Encoding.UTF8.GetBytes($$$"""
        {"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"{{{TestTraceId}}}","spanId":"SPAN",
        "startTimeUnixNano":"18446744073709551615","name":"private-prompt",
        "attributes":[{"key":"gen_ai.usage.input_tokens","value":{"intValue":"9007199254740993"}},
        {"key":"gen_ai.usage.output_tokens","value":{"intValue":"12"}},
        {"key":"gen_ai.usage.completion_tokens","value":{"intValue":"13"}}]}]}]}]}
        """.Replace("SPAN", span)));

    [Fact]
    public void Import_VerifiedStoredRecords_PreservesPrecisionConflictsOmissionsAndIdempotence()
    {
        using var store = Store();
        store.Accept(Batch());
        using var writer = Writer();
        var indexer = new OtlpObservationIndexer(writer);
        var first = indexer.Import("observations", store);
        Assert.True(first.Complete); Assert.Equal(1, first.Changed);
        var second = indexer.Import("observations", store);
        Assert.True(second.Complete); Assert.Equal(1, second.Unchanged); Assert.Equal(0, second.Changed);
        using var connection = SqliteEvidenceIndexSchema.Open(Database, 1);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT integer_value FROM observed_fields WHERE field_name='tokens.input'";
        Assert.Equal(9007199254740993L, command.ExecuteScalar());
        command.CommandText = "SELECT start_nanos FROM observed_spans";
        Assert.Equal("18446744073709551615", command.ExecuteScalar());
        command.CommandText = "SELECT state,integer_value,sources_json FROM observed_fields WHERE field_name='tokens.output'";
        using (var reader = command.ExecuteReader())
        {
            Assert.True(reader.Read()); Assert.Equal("Conflict", reader.GetString(0)); Assert.True(reader.IsDBNull(1));
            using var sources = JsonDocument.Parse(reader.GetString(2));
            Assert.Equal(new long[] { 12, 13 }, sources.RootElement.EnumerateArray().Select(v => v.GetProperty("Integer").GetInt64()).Order());
        }
        command.CommandText = "SELECT removals_json FROM observation_batches";
        using var removals = JsonDocument.Parse((string)command.ExecuteScalar()!);
        Assert.Equal(1, removals.RootElement.GetProperty("SpanNames").GetInt64());
        command.CommandText = "SELECT count(*) FROM evaluation_runs";
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Fact]
    public void Import_BudgetOrCorruptSource_ReportsIncompleteWithoutDeletingPriorIndexRows()
    {
        using var store = Store();
        var first = store.Accept(Batch()); store.Accept(Batch("1123456789abcdef"));
        using var writer = Writer();
        var indexer = new OtlpObservationIndexer(writer);
        var partial = indexer.Import("root", store, maximumRecords: 1);
        Assert.False(partial.Complete); Assert.Equal(1, partial.Processed);
        Assert.True(indexer.Import("root", store).Complete);
        var path = Path.Combine(_root, "observations", "records", first.Id + ".json");
        var bytes = File.ReadAllBytes(path); bytes[0] = (byte)'['; File.WriteAllBytes(path, bytes);
        var failed = indexer.Import("root", store);
        Assert.False(failed.Complete); Assert.Single(failed.Issues); Assert.Equal(1, failed.Unchanged);
        Assert.NotNull(writer.Find("root", "records/" + first.Id + ".json"));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}

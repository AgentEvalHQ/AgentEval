// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Results.Observations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace AgentEval.RecordedTools.Tests;

// Offline execution of actual file/SQLite/tool/Activity boundaries, not configured-provider acceptance.
[Collection("Recorded activity sources")]
public sealed class DeclaredRuntimeBoundaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ae-declared-runtime-" + Guid.NewGuid().ToString("N"));
    private string FilePath(string name) { Directory.CreateDirectory(_root); return Path.Combine(_root, name); }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tools_OptionalDeclaredDatabase_PreservesRealResultsHierarchyAndUnknownDefault(bool declared)
    {
        var calibration = FilePath("calibration.json"); await File.WriteAllTextAsync(calibration, "{\"value\":21}");
        var databasePath = FilePath("calibration.sqlite");
        var database = declared ? CalibrationDatabase.Create(databasePath, 21) : null;
        var hash = declared ? SHA256.HashData(File.ReadAllBytes(databasePath)) : null;
        using var recording = new ActivityRecording(32); using var cancellation = new CancellationTokenSource();
        using (var turn = declared ? DeclaredDetail.Begin("offline logical turn", OtlpSpanDetailLevel.Turn) : ActivityRecording.Source.StartActivity("offline original mode"))
        using (var agent = declared ? DeclaredDetail.Begin("offline agent boundary", OtlpSpanDetailLevel.Agent) : null)
        {
            var tools = new LocalTools(calibration, false, 4, cancellation, database); var functions = tools.Functions().Cast<AIFunction>().ToArray();
            var first = ((JsonElement)(await functions[0].InvokeAsync(new AIFunctionArguments()))!).GetString()!;
            Assert.Equal("unavailable", (string?)JsonNode.Parse(first)!["status"]);
            var second = ((JsonElement)(await functions[0].InvokeAsync(new AIFunctionArguments()))!).GetString()!;
            Assert.Equal(21, (int)JsonNode.Parse(second)!["value"]!);
            var args = new AIFunctionArguments(); args["value"] = 21;
            Assert.Equal(42, ((JsonElement)(await functions[1].InvokeAsync(args))!).GetInt32());
            Assert.Equal(new[] { "read_calibration", "read_calibration", "double_value" }, tools.Order);
        }
        var decoded = new OtlpJsonTraceDecoder().Decode(Encoding.UTF8.GetBytes(recording.ToOtlp().ToJsonString()));
        var spans = new OtlpTraceNormalizer().Normalize(decoded);
        if (!declared)
        {
            Assert.All(spans, span => Assert.Equal(OtlpFieldState.Missing, span.Field(OtlpSpanDetailLevels.FieldName).State));
            Assert.False(File.Exists(databasePath)); return;
        }
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(databasePath)));
        Assert.Equal(new long[] { 0, 1, 2, 3, 4 }, spans.Select(s => Assert.IsType<OtlpValue.Integer>(s.Field(OtlpSpanDetailLevels.FieldName).Value).Value).Distinct().Order());
        Assert.All(spans, span => Assert.Equal(OtlpSpanDetailLevels.Profile, Assert.Single(span.Field(OtlpSpanDetailLevels.FieldName).Sources).Profile));
        var query = Assert.Single(spans.Where(s => s.Field(OtlpSpanDetailLevels.FieldName).Value is OtlpValue.Integer { Value: 4 }));
        var operation = spans.Single(s => s.SpanId == query.ParentSpanId);
        Assert.Equal(new OtlpValue.Integer(3), operation.Field(OtlpSpanDetailLevels.FieldName).Value);
        var tool = spans.Single(s => s.SpanId == operation.ParentSpanId);
        Assert.Equal(new OtlpValue.Integer(2), tool.Field(OtlpSpanDetailLevels.FieldName).Value);
        Assert.Equal("read_calibration", Assert.IsType<OtlpValue.Text>(tool.Field("tool.name").Value).Value);
        var rawQuery = decoded.Resources.SelectMany(r => r.Scopes).SelectMany(s => s.Spans).Single(s => s.SpanId == query.SpanId);
        Assert.Equal(1, rawQuery.Status!.Code);
        Assert.Contains(rawQuery.Attributes, a => a.Key == "db.query.text" && a.Value is OtlpValue.Text { Value: "SELECT value FROM calibration WHERE name=$name;" });
        Assert.Contains(rawQuery.Events, e => e.Name == "query.completed");
    }

    [Fact]
    public async Task Database_MissingRow_RecordsActualFailureWithoutSupplyingZero()
    {
        var path = FilePath("missing.sqlite"); var database = CalibrationDatabase.Create(path, 21);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        { connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "DELETE FROM calibration;"; command.ExecuteNonQuery(); }
        using var recording = new ActivityRecording(4);
        await Assert.ThrowsAsync<InvalidDataException>(() => database.ReadCurrentAsync(CancellationToken.None));
        var decoded = new OtlpJsonTraceDecoder().Decode(Encoding.UTF8.GetBytes(recording.ToOtlp().ToJsonString()));
        var span = Assert.Single(decoded.Resources.SelectMany(r => r.Scopes).SelectMany(s => s.Spans));
        Assert.Equal(2, span.Status!.Code); Assert.Contains(span.Events, e => e.Name == "query.failed");
        Assert.DoesNotContain(span.Attributes, a => a.Key == "db.response.returned_rows");
    }

    [Fact]
    public async Task Database_CancelledRead_DoesNotReportACompletedQuery()
    {
        var database = CalibrationDatabase.Create(FilePath("cancel.sqlite"), 21);
        using var recording = new ActivityRecording(4); using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => database.ReadCurrentAsync(cancellation.Token));
        var decoded = new OtlpJsonTraceDecoder().Decode(Encoding.UTF8.GetBytes(recording.ToOtlp().ToJsonString()));
        var span = Assert.Single(decoded.Resources.SelectMany(r => r.Scopes).SelectMany(s => s.Spans));
        Assert.Equal(2, span.Status!.Code); Assert.DoesNotContain(span.Events, e => e.Name == "query.completed");
    }

    [Fact]
    public void Database_ExistingInput_RefusesOverwrite()
    {
        var path = FilePath("existing.sqlite"); CalibrationDatabase.Create(path, 21); var bytes = File.ReadAllBytes(path);
        Assert.Throws<ArgumentException>(() => CalibrationDatabase.Create(path, 99)); Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void Detail_UndefinedLevel_RefusesBeforeCreatingAnActivity()
    {
        using var recording = new ActivityRecording(4);
        Assert.Throws<ArgumentOutOfRangeException>(() => DeclaredDetail.Begin("invalid", (OtlpSpanDetailLevel)5)); Assert.Equal(0, recording.Count);
    }

    public void Dispose()
    {
        var path = Path.GetFullPath(_root); var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(temp, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Temporary cleanup escaped its root.");
        if (Directory.Exists(path)) Directory.Delete(path, true);
    }
}

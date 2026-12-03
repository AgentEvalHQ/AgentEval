// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Diagnostics;
using AgentEval.Results.Observations;
using Microsoft.Data.Sqlite;

namespace AgentEval.RecordedTools;

// A physical sample-owned input database. Setup is outside the evaluated turn; evaluation only reads it.
internal sealed class CalibrationDatabase(string path)
{
    internal const string SelectCurrent = "SELECT value FROM calibration WHERE name=$name;";
    internal static CalibrationDatabase Create(string path, int value)
    {
        if (!Path.IsPathFullyQualified(path) || File.Exists(path) || Directory.Exists(path))
            throw new ArgumentException("Expected: a new absolute database path. Actual: existing or relative path. Suggestions: use the new ignored input directory. Because: calibration evidence must never be overwritten.", nameof(path));
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE calibration(name TEXT PRIMARY KEY, value INTEGER NOT NULL); INSERT INTO calibration(name,value) VALUES($name,$value);";
        command.Parameters.AddWithValue("$name", "current"); command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
        return new(path);
    }

    internal async Task<int> ReadCurrentAsync(CancellationToken cancellationToken)
    {
        using var query = DeclaredDetail.Begin("SELECT current calibration", OtlpSpanDetailLevel.Query);
        query.SetTag("db.system.name", "sqlite"); query.SetTag("db.operation.name", "SELECT");
        query.SetTag("db.query.text", SelectCurrent);
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await connection.OpenAsync(cancellationToken);
            using var command = connection.CreateCommand();
            command.CommandText = SelectCurrent;
            command.Parameters.AddWithValue("$name", "current");
            var scalar = await command.ExecuteScalarAsync(cancellationToken);
            if (scalar is not long value) throw new InvalidDataException("Expected: one integer calibration row. Actual: missing or noninteger scalar. Suggestions: restore the frozen input database. Because: a missing value cannot become zero.");
            query.SetTag("db.response.returned_rows", 1L); query.SetStatus(ActivityStatusCode.Ok);
            query.AddEvent(new("query.completed"));
            return checked((int)value);
        }
        catch (Exception error)
        {
            query.SetStatus(ActivityStatusCode.Error, error.GetType().Name);
            query.AddEvent(new("query.failed", tags: new ActivityTagsCollection { ["exception.type"] = error.GetType().Name }));
            throw;
        }
    }
}

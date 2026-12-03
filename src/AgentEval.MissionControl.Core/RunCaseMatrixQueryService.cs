// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Suites;

namespace AgentEval.MissionControl.Core;

/// <summary>Explicit requested column window and case page from one indexed revision.</summary>
public sealed record RunCaseMatrixRequest(string AnchorSourceId, string IndexInstanceId, long IndexGeneration,
    IReadOnlyList<string> SourceIds, AefTime At, int Offset = 0, int PageSize = 50);

/// <summary>Scoped availability of a case result in a particular run.</summary>
public enum RunCaseMatrixCellState
{
    /// <summary>One principal recorded case result is available.</summary>
    Recorded,
    /// <summary>The case was planned but absent from this run.</summary>
    NotRecorded,
    /// <summary>Trials exist but the producer recorded no principal case result.</summary>
    NoCaseResult,
    /// <summary>Multiple roots prevent selection of one principal verdict.</summary>
    MultipleResults,
    /// <summary>This run’s suite does not establish row alignment.</summary>
    IncompatibleSuite,
}

/// <summary>Read-only case verdict with the source’s exact result identifier for inspection.</summary>
public sealed record RunCaseMatrixCell(RunCaseMatrixCellState State, string? ResultId = null,
    string? SealedState = null, string? EffectiveState = null, AefLineageTrials? RecordedTrials = null);

/// <summary>Cases are aligned by the verified frozen roster, never by display label.</summary>
public sealed record RunCaseMatrixRow(string CaseId, IReadOnlyList<RunCaseMatrixCell> Cells);

/// <summary>Column identity, optional verified snapshot and counts across the entire frozen roster.</summary>
public sealed record RunCaseMatrixColumn(string SourceId, LineageBinding Run, string RunId, string? SubjectRef, string? SubjectVersion,
    string SuiteCompatibility, string? SnapshotDigest, string? PolicyDigest, int? RecordedCases, int? EffectivePassedCases, int? UnexpectedObservedCases);

/// <summary>Matrix projection from one selected revision and display time.</summary>
public sealed record RunCaseMatrixPage(string AnchorSourceId, string IndexInstanceId, long IndexGeneration, string At,
    string DefinitionDigest, int Offset, int Total, IReadOnlyList<RunCaseMatrixColumn> Columns, IReadOnlyList<RunCaseMatrixRow> Rows);

/// <summary>Opens a bounded case matrix without changing the independent comparison verdicts.</summary>
public interface IRunCaseMatrixQueryService
{
    /// <summary>Reads the exact selected runs and case page under the displayed index revision.</summary>
    QueryResult<RunCaseMatrixPage> Read(RunCaseMatrixRequest request, CancellationToken token = default);
}

/// <summary>Composes verified suite identity, lineage and exact revision checks for a case grid.</summary>
public sealed class RunCaseMatrixQueryService(IEvidenceSourceLookup lookup, ISuiteQueryService suites,
    ILineageQueryService lineage, ISuiteCompatibilityEvaluator compatibility) : IRunCaseMatrixQueryService
{
    /// <summary>Maximum columns in each requested window.</summary>
    public const int ColumnPageSize = 8;

    /// <inheritdoc />
    public QueryResult<RunCaseMatrixPage> Read(RunCaseMatrixRequest request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (request is null || !Hash(request.AnchorSourceId) || string.IsNullOrWhiteSpace(request.IndexInstanceId) ||
            request.IndexInstanceId.Length > 256 || request.IndexGeneration < 0 || !request.At.IsValid || request.Offset < 0 ||
            request.PageSize is < 1 or > 100 || request.SourceIds is null || request.SourceIds.Count is < 1 or > ColumnPageSize ||
            request.SourceIds.Any(id => !Hash(id)) || request.SourceIds.Distinct(StringComparer.Ordinal).Count() != request.SourceIds.Count)
            return new(QueryState.InvalidRequest, null, "invalid-case-matrix-request");

        var anchorResult = suites.Identity(request.AnchorSourceId, token);
        if (anchorResult.Data is not { } anchor) return new(anchorResult.State, null, anchorResult.Code);
        if (!Matches(anchor, request)) return Changed();
        if (anchor.Identity.Definition is not { Frozen: true } definition || anchor.Identity.Scope != "definition")
            return new(QueryState.Unavailable, null, "matrix-frozen-definition-required");

        var planned = definition.CaseIds.ToHashSet(StringComparer.Ordinal);
        var cases = definition.CaseIds.Order(StringComparer.Ordinal).Skip(request.Offset).Take(request.PageSize).ToArray();
        var columns = new List<RunCaseMatrixColumn>();
        var projections = new List<IReadOnlyDictionary<string, RecordedRunCase>?>();
        foreach (var id in request.SourceIds)
        {
            token.ThrowIfCancellationRequested();
            var selection = id == request.AnchorSourceId ? anchorResult : suites.Identity(id, token);
            if (selection.Data is not { } selected) return new(selection.State, null, selection.Code);
            if (!Matches(selected, request)) return Changed();
            var binding = new LineageBinding(selected.IndexInstanceId, selected.IndexGeneration, selected.Identity.RunHash);
            var alignment = compatibility.Compare(anchor.Identity, selected.Identity);
            var column = new RunCaseMatrixColumn(id, binding, selected.Identity.RunId, selected.Identity.SubjectRef,
                selected.Identity.SubjectVersion, alignment.Reason, null, null, null, null, null);
            if (!alignment.Compatible)
            {
                columns.Add(column);
                projections.Add(null);
                continue;
            }

            var read = lineage.Read(new(id, request.At, binding), token);
            if (read.Data is not { } graph) return new(read.State, null, read.Code);
            if (graph.SourceId != id || graph.Binding != binding) return Changed();
            var projection = RecordedRunCases.Group(graph.Graph).ToDictionary(row => row.Id, StringComparer.Ordinal);
            columns.Add(column with
            {
                SnapshotDigest = graph.Graph.SnapshotDigest, PolicyDigest = graph.Graph.PolicyDigest,
                RecordedCases = projection.Count(pair => planned.Contains(pair.Key) && pair.Value.Principal is not null),
                EffectivePassedCases = projection.Count(pair => planned.Contains(pair.Key) && pair.Value.Principal?.EffectiveState == "passed"),
                UnexpectedObservedCases = projection.Count(pair => !planned.Contains(pair.Key)),
            });
            projections.Add(projection);
        }

        var rows = cases.Select(id => new RunCaseMatrixRow(id, projections.Select(projection => Cell(projection, id)).ToArray())).ToArray();
        var page = new RunCaseMatrixPage(request.AnchorSourceId, request.IndexInstanceId, request.IndexGeneration, request.At.ToString(),
            definition.Digest, request.Offset, definition.CaseIds.Count, columns, rows);
        if (!QueryJsonBudget.Fits(page, 2 << 20)) return new(QueryState.ResourceLimit, null, "case-matrix-response-limit");

        EvidenceSourceSelection? now;
        try { now = lookup.Find(request.AnchorSourceId, token); }
        catch (EvidenceIndexException error)
        {
            return error.Code is "size-limit" or "page-byte-limit"
                ? new(QueryState.ResourceLimit, null, "case-matrix-index-limit")
                : new(QueryState.Unavailable, null, "case-matrix-index-unavailable");
        }
        if (now is null || now.InstanceId != request.IndexInstanceId || now.Generation != request.IndexGeneration ||
            now.Run?.RunHash != anchor.Identity.RunHash) return Changed();
        token.ThrowIfCancellationRequested();
        return new(QueryState.Available, page, null);
    }

    private static RunCaseMatrixCell Cell(IReadOnlyDictionary<string, RecordedRunCase>? column, string id)
    {
        if (column is null) return new(RunCaseMatrixCellState.IncompatibleSuite);
        if (!column.TryGetValue(id, out var recorded)) return new(RunCaseMatrixCellState.NotRecorded);
        if (recorded.Principal is { } result)
            return new(RunCaseMatrixCellState.Recorded, result.ResultId, result.SealedState, result.EffectiveState, result.Trials);
        return new(recorded.Roots.Count == 0 ? RunCaseMatrixCellState.NoCaseResult : RunCaseMatrixCellState.MultipleResults);
    }

    private static bool Matches(VerifiedSuiteEvidence identity, RunCaseMatrixRequest request) =>
        identity.IndexInstanceId == request.IndexInstanceId && identity.IndexGeneration == request.IndexGeneration;

    private static QueryResult<RunCaseMatrixPage> Changed() => new(QueryState.StaleCursor, null, "selection-changed");

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}

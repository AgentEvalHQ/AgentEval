// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Indexing;
using AgentEval.Results.Adapters.Reading;
using AgentEval.Results.Json;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;
using AgentEval.Results.Suites;

namespace AgentEval.MissionControl.Core;

/// <summary>Initial explanation of one exact sealed evaluation, including its initial selection.</summary>
public sealed record RecordedExplanation(QueryResult<VerifiedSuiteEvidence> Identity, SelectedLineage Lineage,
    QueryResult<SelectedRunOverview> Overview, AefLineageReference Reference, SelectedResultDetail? Detail,
    ITraceViewportSession? PreparedTrace);

/// <summary>Reads an initial explanation from one owned, verified capture.</summary>
public interface IRecordedExplanationQueryService
{
    /// <summary>Requires the expected indexed authority and rechecks the live source before returning any projection.</summary>
    QueryResult<RecordedExplanation> Read(LineageQueryRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Projects suite identity, overview and initial lineage from the same authoritative bytes.</summary>
public sealed class RecordedExplanationQueryService : IRecordedExplanationQueryService
{
    private const int MaxResponseBytes = 2 << 20;
    private readonly ConfiguredAefSelection _selection;
    private readonly TrustPolicy? _policy;
    private readonly SuiteIdentityReader _identity;
    private readonly AefLineageLimits _limits = new();

    /// <summary>Uses the supplied configured roots and trust policy for all explanation projections.</summary>
    public RecordedExplanationQueryService(IEvidenceSourceLookup lookup, IEnumerable<EvidenceIndexRoot> roots,
        TrustPolicy? policy = null)
    {
        _selection = new(lookup, roots);
        _policy = policy;
        _identity = new(policy);
    }

    /// <inheritdoc />
    public QueryResult<RecordedExplanation> Read(LineageQueryRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request is null || !Hash(request.SourceId) || !request.At.IsValid || request.Expected is not { } expected ||
            !Hash(expected.RunHash) || expected.IndexGeneration < 0 ||
            string.IsNullOrWhiteSpace(expected.IndexInstanceId) || expected.IndexInstanceId.Length > 256)
            return new(QueryState.InvalidRequest, null, "invalid-lineage-request");

        try
        {
            var resolved = _selection.Resolve(request.SourceId, cancellationToken);
            if (resolved.Data is not { } source) return new(resolved.State, null, resolved.Code);
            var binding = new LineageBinding(source.Selection.InstanceId, source.Selection.Generation, source.RunHash);
            if (binding != expected) return Stale();
            return AefLineageReader.ReadCapture(source.Directory, source.RunHash, request.At, _limits, _policy,
                cancellationToken, capture => Project(source, request.SourceId, binding, capture, cancellationToken));
        }
        catch (EvidenceIndexException error) when (error.Code is "lineage-limit" or "page-byte-limit" or "size-limit")
        { return new(QueryState.ResourceLimit, null, "lineage-limit"); }
        catch (Exception error) when (error is EvidenceIndexException or IOException or UnauthorizedAccessException or FormatException or AefReadException)
        { return new(QueryState.Unavailable, null, "explanation-unavailable"); }
    }

    private QueryResult<RecordedExplanation> Project(ResolvedAefSelection source, string sourceId, LineageBinding binding,
        AefLineageReader.LineageCapture capture, CancellationToken token)
    {
        var graph = new SelectedLineage(sourceId, binding, capture.Graph);
        if (!QueryJsonBudget.Fits(graph, _limits.MaxResponseBytes))
            return new(QueryState.ResourceLimit, null, "lineage-response-limit");
        var reference = capture.Graph.GateRoots.FirstOrDefault() ?? capture.Graph.ResultRoots.FirstOrDefault();
        if (reference is null) return new(QueryState.NotFound, null, "lineage-root-not-found");

        var identity = new VerifiedSuiteEvidence(sourceId, binding.IndexInstanceId, binding.IndexGeneration,
            _identity.ReadVerifiedSnapshot(capture.Documents, capture.Verification, _policy));
        var overview = new SelectedRunOverview(sourceId, binding, AefRunOverviewReader.Project(capture.Documents,
            AefVerifiedRun.Describe(capture.Documents, capture.Verification), binding.RunHash, token));
        var overviewRead = QueryJsonBudget.Fits(overview, MaxResponseBytes)
            ? new QueryResult<SelectedRunOverview>(QueryState.Available, overview, null)
            : new QueryResult<SelectedRunOverview>(QueryState.ResourceLimit, null, "run-overview-response-limit");

        SelectedResultDetail? detail = null;
        TraceViewportQueryService.Session? prepared = null;
        if (reference.Kind == "result")
        {
            var result = capture.ProjectResult(reference.Id, token);
            if (result is null) return new(QueryState.Unavailable, null, "explanation-detail-unavailable");
            detail = new(sourceId, binding.IndexInstanceId, binding.IndexGeneration, result);
            prepared = PrepareTrace(capture, sourceId, source, binding, reference.Id, token);
        }

        if (!IsCurrent(source, sourceId, capture.Documents.Folder, prepared, token)) return Stale();
        token.ThrowIfCancellationRequested();
        var identityRead = new QueryResult<VerifiedSuiteEvidence>(QueryState.Available, identity, null);
        return new(QueryState.Available, new(identityRead, graph, overviewRead, reference, detail, prepared), null);
    }

    private TraceViewportQueryService.Session? PrepareTrace(AefLineageReader.LineageCapture capture, string sourceId,
        ResolvedAefSelection source, LineageBinding binding, string resultId, CancellationToken token)
    {
        try
        {
            var snapshot = capture.ProjectTrace(resultId, token);
            if (snapshot is null) return null;
            var selection = new TraceViewportSelection(sourceId, binding, capture.Graph.At, snapshot.Trace);
            return QueryJsonBudget.Fits(selection, MaxResponseBytes) ? new(_selection, source, selection, snapshot) : null;
        }
        catch (Exception error) when (error is EvidenceIndexException or IOException or UnauthorizedAccessException or FormatException or AefReadException)
        {
            // Trace preparation is optional. The verified initial result remains available.
            return null;
        }
    }

    private bool IsCurrent(ResolvedAefSelection source, string sourceId, AefRunFolder folder,
        TraceViewportQueryService.Session? prepared, CancellationToken token)
    {
        try
        {
            if (prepared is not null) return prepared.IsCurrent(token);
            var stamp = new AefTraceSourceStamp(folder, token);
            return _selection.Resolve(sourceId, token).Data == source &&
                stamp.Matches(AefRunFolder.Open(source.Directory), token) &&
                _selection.Resolve(sourceId, token).Data == source;
        }
        catch (Exception error) when (error is EvidenceIndexException or IOException or UnauthorizedAccessException)
        { return false; }
    }

    private static QueryResult<RecordedExplanation> Stale() => new(QueryState.StaleCursor, null, "selection-changed");
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}

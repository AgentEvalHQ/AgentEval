// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Signatures;

namespace AgentEval.MissionControl.Core;

/// <summary>One configured sealed source, explicit view time and exact trace or result selection.</summary>
public sealed record TraceViewportRequest(string SourceId, AefTime At, string? TraceId = null,
    string? ResultId = null, LineageBinding? Expected = null);

/// <summary>Path-free authority and trace coverage for an open viewport.</summary>
public sealed record TraceViewportSelection(string SourceId, LineageBinding Binding, string At, AefTraceViewportTrace Trace);

/// <summary>One exact response from the prepared trace and its index binding.</summary>
public sealed record TraceViewportResult<T>(string SourceId, LineageBinding Binding, string TraceId, T Value) where T : class;

/// <summary>Host-owned prepared viewport that checks source and index freshness before publishing every result.</summary>
public interface ITraceViewportSession
{
    /// <summary>The exact selected trace, including visible and untimed coverage.</summary>
    TraceViewportSelection Selection { get; }

    /// <summary>Reads bounded pixel buckets for the requested window and lanes.</summary>
    QueryResult<TraceViewportResult<AefTraceViewportPage>> ReadViewport(AefTraceViewportWindow window, CancellationToken cancellationToken = default);

    /// <summary>Reads one exact span in the selected trace, without following external links or loading blobs.</summary>
    QueryResult<TraceViewportResult<AefTraceViewportSpan>> ReadSpan(string spanId, CancellationToken cancellationToken = default);

    /// <summary>Reads one exact event by span and zero-based producer ordinal.</summary>
    QueryResult<TraceViewportResult<AefTraceViewportEvent>> ReadEvent(string spanId, int ordinal, CancellationToken cancellationToken = default);
}

/// <summary>Opens a verified trace for bounded viewport and exact-detail queries.</summary>
public interface ITraceViewportQueryService
{
    /// <summary>Prepares the selected trace. The caller owns the resulting session for the lifetime of its open view.</summary>
    QueryResult<ITraceViewportSession> Open(TraceViewportRequest request, CancellationToken cancellationToken = default);
}

/// <summary>A verified trace session with bounded access to exact members of its displayed buckets.</summary>
public interface ITraceViewportFoldSession : ITraceViewportSession
{
    /// <summary>Reads one page from a bucket under the same source and index freshness checks as viewport pages.</summary>
    QueryResult<TraceViewportResult<AefTraceFoldPage>> ReadFold(AefTraceFoldRequest request, CancellationToken cancellationToken = default);
}

/// <summary>One verified graph, its exact selected result and a source-bound trace session.</summary>
public sealed record PreparedTraceTrial(SelectedLineage Graph, SelectedResultDetail Detail, ITraceViewportSession Session);

/// <summary>Prepares a linked oversized trial through the same configured evidence authority as a viewport.</summary>
public interface ITraceTrialQueryService
{
    /// <summary>Prepares the exact trial and checks that its source and index remain current before publishing.</summary>
    QueryResult<PreparedTraceTrial> PrepareTrial(TraceViewportRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Uses existing configured index roots and the verified AEF path to provide a bounded recording viewport.</summary>
public sealed class TraceViewportQueryService : ITraceViewportQueryService, ITraceTrialQueryService
{
    private const int MaxResponseBytes = 2 << 20;
    private readonly ConfiguredAefSelection _selection;
    private readonly IAefTraceViewportReader _reader;
    private readonly IAefTraceTrialReader? _trials;
    private readonly TrustPolicy? _policy;
    private readonly AefLineageLimits _lineageLimits = new();

    /// <summary>Reads only from explicitly configured roots and optionally verifies the caller's trust policy.</summary>
    public TraceViewportQueryService(IEvidenceSourceLookup lookup, IAefTraceViewportReader reader,
        IEnumerable<EvidenceIndexRoot> roots, TrustPolicy? policy = null)
        : this(lookup, reader, roots, policy, null) { }

    /// <summary>Composes the optional single-capture trial reader under the same root and view-time authority.</summary>
    public TraceViewportQueryService(IEvidenceSourceLookup lookup, IAefTraceViewportReader reader,
        IEnumerable<EvidenceIndexRoot> roots, TrustPolicy? policy, IAefTraceTrialReader? trials)
    {
        _selection = new(lookup, roots);
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _policy = policy;
        _trials = trials;
    }

    /// <inheritdoc />
    public QueryResult<ITraceViewportSession> Open(TraceViewportRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Valid(request))
            return new(QueryState.InvalidRequest, null, "invalid-trace-viewport");

        return Read<ITraceViewportSession>(() =>
        {
            var outcome = _selection.Resolve(request.SourceId, cancellationToken);
            if (outcome.Data is not { } source) return new(outcome.State, null, outcome.Code);
            var binding = new LineageBinding(source.Selection.InstanceId, source.Selection.Generation, source.RunHash);
            if (request.Expected is not null && request.Expected != binding) return Stale<ITraceViewportSession>();
            var snapshot = _reader.Read(source.Directory, source.RunHash, request.TraceId, request.ResultId, _policy, cancellationToken);
            if (snapshot.Trace.RunHash != source.RunHash || snapshot.Trace.SelectedResultId != request.ResultId ||
                request.TraceId is not null && snapshot.Trace.TraceId != request.TraceId)
                return new(QueryState.Unavailable, null, "trace-identity-mismatch");
            var selection = new TraceViewportSelection(request.SourceId, binding, request.At.ToString(), snapshot.Trace);
            if (!QueryJsonBudget.Fits(selection, MaxResponseBytes)) return Limit<ITraceViewportSession>();
            var session = new Session(_selection, source, selection, snapshot);
            return session.IsCurrent(cancellationToken) ? new(QueryState.Available, session, null) : Stale<ITraceViewportSession>();
        });
    }

    /// <inheritdoc />
    public QueryResult<PreparedTraceTrial> PrepareTrial(TraceViewportRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Valid(request) || request.ResultId is not { } resultId || request.TraceId is not null || request.Expected is null)
            return new(QueryState.InvalidRequest, null, "invalid-trace-viewport");
        if (_trials is null) return new(QueryState.NotConfigured, null, "not-configured");
        return Read<PreparedTraceTrial>(() =>
        {
            var outcome = _selection.Resolve(request.SourceId, cancellationToken);
            if (outcome.Data is not { } source) return new(outcome.State, null, outcome.Code);
            var binding = new LineageBinding(source.Selection.InstanceId, source.Selection.Generation, source.RunHash);
            if (request.Expected != binding) return Stale<PreparedTraceTrial>();
            var read = _trials.ReadTraceTrial(source.Directory, source.RunHash, resultId, request.At,
                _lineageLimits, _policy, cancellationToken);
            if (read is null) return new(QueryState.NotFound, null, "trace-viewport-not-found");

            var time = request.At.ToString();
            var snapshot = read.Trace;
            var trace = snapshot.Trace;
            var graph = read.Graph;
            var detail = read.Detail;
            var result = graph.Results.SingleOrDefault(node => node.ResultId == resultId);
            if (graph.Integrity != "intact" || !Matches(graph.RunHash, graph.At, graph.SnapshotDigest, graph.PolicyDigest) ||
                !Matches(detail.RunHash, detail.At, detail.SnapshotDigest, detail.PolicyDigest) ||
                graph.RunId != trace.RunId || trace.SelectedResultId != resultId || detail.ResultId != resultId ||
                result?.TraceLink is null || result.SealedState != detail.SealedState || result.EffectiveState != detail.EffectiveState)
                return new(QueryState.Unavailable, null, "trace-identity-mismatch");

            var selectedGraph = new SelectedLineage(request.SourceId, binding, graph);
            var selectedDetail = new SelectedResultDetail(request.SourceId, binding.IndexInstanceId, binding.IndexGeneration, detail);
            var selection = new TraceViewportSelection(request.SourceId, binding, time, trace);
            if (!QueryJsonBudget.Fits(selectedGraph, _lineageLimits.MaxResponseBytes) ||
                !QueryJsonBudget.Fits(selectedDetail, MaxResponseBytes) || !QueryJsonBudget.Fits(selection, MaxResponseBytes))
                return Limit<PreparedTraceTrial>();
            var session = new Session(_selection, source, selection, snapshot);
            return session.IsCurrent(cancellationToken)
                ? new(QueryState.Available, new(selectedGraph, selectedDetail, session), null)
                : Stale<PreparedTraceTrial>();

            bool Matches(string hash, string at, string snapshotDigest, string policyDigest) =>
                hash == binding.RunHash && trace.RunHash == binding.RunHash && at == time &&
                snapshotDigest == trace.SnapshotDigest && policyDigest == trace.PolicyDigest;
        });
    }

    private static bool Valid([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] TraceViewportRequest? request) =>
        request is not null && request.At.IsValid && Hex(request.SourceId, 64) &&
        (request.Expected is not { } expected || !string.IsNullOrWhiteSpace(expected.IndexInstanceId) &&
            expected.IndexInstanceId.Length <= 256 && expected.IndexGeneration >= 0 && Hex(expected.RunHash, 64));

    internal sealed class Session(ConfiguredAefSelection resolver, ResolvedAefSelection source,
        TraceViewportSelection selection, AefTraceViewportSnapshot snapshot) : ITraceViewportFoldSession
    {
        public TraceViewportSelection Selection => selection;

        public QueryResult<TraceViewportResult<AefTraceViewportPage>> ReadViewport(AefTraceViewportWindow window, CancellationToken cancellationToken) =>
            ReadCurrent(() => snapshot.ReadViewport(window, cancellationToken), cancellationToken);

        public QueryResult<TraceViewportResult<AefTraceFoldPage>> ReadFold(AefTraceFoldRequest request, CancellationToken cancellationToken) =>
            ReadCurrent(() => snapshot.ReadFold(request, cancellationToken), cancellationToken);

        public QueryResult<TraceViewportResult<AefTraceViewportSpan>> ReadSpan(string spanId, CancellationToken cancellationToken) =>
            Hex(spanId, 16) ? ReadCurrent(() => snapshot.ReadSpan(spanId), cancellationToken) : Invalid<AefTraceViewportSpan>(cancellationToken);

        public QueryResult<TraceViewportResult<AefTraceViewportEvent>> ReadEvent(string spanId, int ordinal, CancellationToken cancellationToken) =>
            Hex(spanId, 16) && ordinal >= 0 ? ReadCurrent(() => snapshot.ReadEvent(spanId, ordinal), cancellationToken)
                : Invalid<AefTraceViewportEvent>(cancellationToken);

        internal bool IsCurrent(CancellationToken cancellationToken) =>
            MatchesIndex(cancellationToken) && snapshot.MatchesSource(source.Directory, cancellationToken) && MatchesIndex(cancellationToken);

        private bool MatchesIndex(CancellationToken token)
        {
            var current = resolver.Resolve(selection.SourceId, token).Data;
            return current is not null && current.Directory == source.Directory && current.RunHash == source.RunHash &&
                current.Selection.InstanceId == source.Selection.InstanceId && current.Selection.Generation == source.Selection.Generation &&
                current.Selection.Source == source.Selection.Source;
        }

        private QueryResult<TraceViewportResult<T>> ReadCurrent<T>(Func<T?> read, CancellationToken token) where T : class
        {
            token.ThrowIfCancellationRequested();
            return Read<TraceViewportResult<T>>(() =>
            {
                var value = read();
                if (!IsCurrent(token)) return Stale<TraceViewportResult<T>>();
                if (value is null) return new(QueryState.NotFound, null, "trace-viewport-not-found");
                var report = new TraceViewportResult<T>(selection.SourceId, selection.Binding, selection.Trace.TraceId, value);
                return QueryJsonBudget.Fits(report, MaxResponseBytes) ? new(QueryState.Available, report, null) : Limit<TraceViewportResult<T>>();
            });
        }

        private static QueryResult<TraceViewportResult<T>> Invalid<T>(CancellationToken token) where T : class
        {
            token.ThrowIfCancellationRequested();
            return new(QueryState.InvalidRequest, null, "invalid-trace-viewport");
        }
    }

    private static QueryResult<T> Read<T>(Func<QueryResult<T>> read) where T : class
    {
        try { return read(); }
        catch (EvidenceIndexException error)
        {
            return error.Code switch
            {
                "invalid-trace-viewport" => new(QueryState.InvalidRequest, null, error.Code),
                "trace-viewport-limit" or "limit" or "lineage-limit" or "page-byte-limit" => Limit<T>(),
                "trace-viewport-not-found" => new(QueryState.NotFound, null, error.Code),
                _ => new(QueryState.Unavailable, null, "trace-unavailable"),
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException)
        {
            return new(QueryState.Unavailable, null, "trace-unavailable");
        }
    }

    private static QueryResult<T> Stale<T>() where T : class => new(QueryState.StaleCursor, null, "selection-changed");
    private static QueryResult<T> Limit<T>() where T : class => new(QueryState.ResourceLimit, null, "trace-viewport-limit");
    private static bool Hex(string? value, int length) => value?.Length == length && value.All(char.IsAsciiHexDigitLower);
}

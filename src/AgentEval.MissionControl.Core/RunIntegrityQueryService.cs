// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Indexing;
using AgentEval.Results.Adapters.Reading;
using AgentEval.Results.Json;
using AgentEval.Results.Signatures;

namespace AgentEval.MissionControl.Core;

/// <summary>Integrity facts for an exact indexed source, including an integrity refusal when applicable.</summary>
public sealed record SelectedRunIntegrity(string SourceId, LineageBinding Binding, AefRunIntegrity Report);

/// <summary>Bounded custody inspection of an explicitly selected AEF run.</summary>
public interface IRunIntegrityQueryService
{
    /// <summary>Reads the current seal subjects and signer verification under the configured policy.</summary>
    QueryResult<SelectedRunIntegrity> Read(string sourceId, LineageBinding expected, CancellationToken cancellationToken = default);

    /// <summary>Reads the selected inventory row's indexed seal at the exact displayed index revision.</summary>
    QueryResult<SelectedRunIntegrity> ReadIndexed(string sourceId, string indexInstanceId, long indexGeneration, CancellationToken cancellationToken = default);
}

/// <summary>Resolves the configured source before and after checking a bounded copy against the selected seal.</summary>
public sealed class RunIntegrityQueryService : IRunIntegrityQueryService
{
    private readonly ConfiguredAefSelection? _selection;
    private readonly AefRunIntegrityReader _reader = new();
    private readonly TrustPolicy? _policy;

    /// <summary>Creates an unconfigured capability.</summary>
    public RunIntegrityQueryService() { }

    /// <summary>Uses only the explicit index, allowed roots and optional trust policy.</summary>
    public RunIntegrityQueryService(IEvidenceSourceLookup lookup, IEnumerable<EvidenceIndexRoot> roots, TrustPolicy? policy = null)
    {
        _selection = new(lookup, roots);
        _policy = policy;
    }

    /// <inheritdoc />
    public QueryResult<SelectedRunIntegrity> Read(string sourceId, LineageBinding expected, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return expected is not null && Hash(expected.RunHash)
            ? ReadCore(sourceId, expected.IndexInstanceId, expected.IndexGeneration, expected.RunHash, cancellationToken)
            : new(QueryState.InvalidRequest, null, "invalid-run-integrity-request");
    }

    /// <inheritdoc />
    public QueryResult<SelectedRunIntegrity> ReadIndexed(string sourceId, string indexInstanceId, long indexGeneration, CancellationToken cancellationToken = default) =>
        ReadCore(sourceId, indexInstanceId, indexGeneration, null, cancellationToken);

    private QueryResult<SelectedRunIntegrity> ReadCore(string sourceId, string indexInstanceId, long indexGeneration, string? runHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_selection is null) return new(QueryState.NotConfigured, null, "not-configured");
        if (!Hash(sourceId) || indexGeneration < 0 || string.IsNullOrWhiteSpace(indexInstanceId) || indexInstanceId.Length > 256)
            return new(QueryState.InvalidRequest, null, "invalid-run-integrity-request");
        try
        {
            var lookup = _selection.Resolve(sourceId, cancellationToken);
            if (lookup.Data is not { } source) return new(lookup.State, null, lookup.Code);
            var binding = new LineageBinding(source.Selection.InstanceId, source.Selection.Generation, source.RunHash);
            if (binding.IndexInstanceId != indexInstanceId || binding.IndexGeneration != indexGeneration ||
                runHash is not null && binding.RunHash != runHash)
                return new(QueryState.StaleCursor, null, "selection-changed");

            var report = new SelectedRunIntegrity(sourceId, binding, _reader.Read(source.Directory, source.RunHash, _policy, cancellationToken));
            if (_selection.Resolve(sourceId, cancellationToken).Data != source)
                return new(QueryState.StaleCursor, null, "selection-changed");
            if (!QueryJsonBudget.Fits(report, 2 << 20)) return new(QueryState.ResourceLimit, null, "run-integrity-response-limit");
            cancellationToken.ThrowIfCancellationRequested();
            return new(QueryState.Available, report, null);
        }
        catch (AefLimitException)
        { return new(QueryState.ResourceLimit, null, "run-integrity-limit"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or EvidenceIndexException or AefReadException)
        { return new(QueryState.Unavailable, null, "run-integrity-unavailable"); }
    }

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}

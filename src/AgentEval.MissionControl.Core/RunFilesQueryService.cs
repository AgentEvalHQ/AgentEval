// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Indexing;
using AgentEval.Results.Adapters.Reading;
using AgentEval.Results.Json;
using AgentEval.Results.Requirements;
using AgentEval.Results.Signatures;

namespace AgentEval.MissionControl.Core;

/// <summary>Exact source and authority for one verified run file inventory or preview.</summary>
public sealed record RunFilesBinding(string SourceId, LineageBinding Run, string SnapshotDigest, string PolicyDigest);

/// <summary>Detached inventory or file preview, with the selection it proves.</summary>
public sealed record SelectedRunFiles<T>(RunFilesBinding Binding, T Data);

/// <summary>Lists and previews verified seal subjects within configured roots.</summary>
public interface IRunFilesQueryService
{
    /// <summary>Binds the exact indexed seal to its verified snapshot and policy without requiring a lineage graph.</summary>
    QueryResult<RunFilesBinding> Bind(string sourceId, LineageBinding run, CancellationToken token = default);

    /// <summary>Reads one page of exact paths from the bound seal.</summary>
    QueryResult<SelectedRunFiles<AefRunFilePage>> ReadPage(RunFilesBinding binding, int offset, CancellationToken token = default);

    /// <summary>Reads one exact relative seal subject under the current redaction rules.</summary>
    QueryResult<SelectedRunFiles<AefRunFilePreview>> Preview(RunFilesBinding binding, string path, CancellationToken token = default);
}

/// <summary>Discovers declared compliance artifacts for one verified local run.</summary>
public interface IRunComplianceQueryService
{
    /// <summary>Reads producer-recorded facts and typed unavailable declarations under the selected authority.</summary>
    QueryResult<SelectedRunFiles<IReadOnlyList<AefRunComplianceArtifact>>> ReadCompliance(RunFilesBinding binding, CancellationToken token = default);
}

/// <summary>Revalidates source and index identity around each owned run file read.</summary>
public sealed class RunFilesQueryService : IRunFilesQueryService, IRunComplianceQueryService
{
    private readonly ConfiguredAefSelection? _selection;
    private readonly AefRunFilesReader _reader = new();
    private readonly AefComplianceArtifactReader _compliance = new(1 << 20);
    private readonly TrustPolicy? _policy;
    private readonly string? _policyDigest;

    /// <summary>Creates an unconfigured capability.</summary>
    public RunFilesQueryService() { }

    /// <summary>Authorizes only the explicit index roots and selected trust policy.</summary>
    public RunFilesQueryService(IEvidenceSourceLookup lookup, IEnumerable<EvidenceIndexRoot> roots, TrustPolicy? policy = null)
    {
        _selection = new(lookup, roots);
        _policy = policy;
        _policyDigest = RequirementEvidenceReader.PolicyDigest(policy);
    }

    /// <inheritdoc />
    public QueryResult<RunFilesBinding> Bind(string sourceId, LineageBinding run, CancellationToken token = default) =>
        ReadSelection(sourceId, run, directory => new RunFilesBinding(sourceId, run,
            _reader.BindSnapshot(directory, run.RunHash, _policy, token), _policyDigest!), token);

    /// <inheritdoc />
    public QueryResult<SelectedRunFiles<AefRunFilePage>> ReadPage(RunFilesBinding binding, int offset, CancellationToken token = default) =>
        Read(binding, offset >= 0, directory => _reader.ReadPage(directory, binding.Run.RunHash, binding.SnapshotDigest,
            offset, _policy, token), token);

    /// <inheritdoc />
    public QueryResult<SelectedRunFiles<AefRunFilePreview>> Preview(RunFilesBinding binding, string path, CancellationToken token = default) =>
        Read(binding, path is { Length: > 0 and <= 4096 } && !path.Any(char.IsControl),
            directory => _reader.Preview(directory, binding.Run.RunHash, binding.SnapshotDigest, path, _policy, token), token);

    /// <inheritdoc />
    public QueryResult<SelectedRunFiles<IReadOnlyList<AefRunComplianceArtifact>>> ReadCompliance(RunFilesBinding binding, CancellationToken token = default) =>
        Read(binding, true, directory => _compliance.ReadSelected(directory, binding.Run.RunHash, binding.SnapshotDigest, _policy, token), token);

    private QueryResult<SelectedRunFiles<T>> Read<T>(RunFilesBinding binding, bool valid, Func<string, T?> read, CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested();
        if (_selection is null) return new(QueryState.NotConfigured, null, "not-configured");
        if (!valid || binding is null || !ValidSelection(binding.SourceId, binding.Run) ||
            !Hash(binding.SnapshotDigest) || !Hash(binding.PolicyDigest))
            return new(QueryState.InvalidRequest, null, "invalid-run-file-request");
        if (binding.PolicyDigest != _policyDigest) return new(QueryState.StaleCursor, null, "authority-changed");
        return ReadSelection(binding.SourceId, binding.Run, directory => read(directory) is { } data
            ? new SelectedRunFiles<T>(binding, data) : null, token);
    }

    private QueryResult<T> ReadSelection<T>(string sourceId, LineageBinding run, Func<string, T?> read,
        CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested();
        if (_selection is null) return new(QueryState.NotConfigured, null, "not-configured");
        if (!ValidSelection(sourceId, run)) return new(QueryState.InvalidRequest, null, "invalid-run-file-request");

        try
        {
            var lookup = _selection.Resolve(sourceId, token);
            if (lookup.Data is not { } source) return new(lookup.State, null, lookup.Code);
            if (run != new LineageBinding(source.Selection.InstanceId, source.Selection.Generation, source.RunHash))
                return new(QueryState.StaleCursor, null, "selection-changed");

            var result = read(source.Directory);
            if (_selection.Resolve(sourceId, token).Data != source)
                return new(QueryState.StaleCursor, null, "selection-changed");
            if (result is null) return new(QueryState.NotFound, null, "file-not-sealed");
            if (!QueryJsonBudget.Fits(result, 1 << 20)) return new(QueryState.ResourceLimit, null, "run-file-response-limit");
            token.ThrowIfCancellationRequested();
            return new(QueryState.Available, result, null);
        }
        catch (AefRunFilesChangedException) { return new(QueryState.StaleCursor, null, "raw-snapshot-changed"); }
        catch (AefLimitException) { return new(QueryState.ResourceLimit, null, "run-file-limit"); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or EvidenceIndexException or AefReadException)
        { return new(QueryState.Unavailable, null, "run-file-unavailable"); }
    }

    private static bool ValidSelection(string? sourceId, LineageBinding? run) => Hash(sourceId) && run is not null &&
        Hash(run.RunHash) && !string.IsNullOrWhiteSpace(run.IndexInstanceId) && run.IndexInstanceId.Length <= 256 && run.IndexGeneration >= 0;

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}

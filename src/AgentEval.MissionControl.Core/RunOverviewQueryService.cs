// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Indexing;
using AgentEval.Results.Adapters.Reading;

namespace AgentEval.MissionControl.Core;

/// <summary>Run overview attached to the exact indexed source and seal that authorize its use.</summary>
public sealed record SelectedRunOverview(string SourceId, LineageBinding Binding, AefRunOverview Overview);

/// <summary>Bounded read access to recorded run overview facts.</summary>
public interface IRunOverviewQueryService
{
    /// <summary>Revalidates the selected source binding before returning detached run facts.</summary>
    QueryResult<SelectedRunOverview> Read(string sourceId, LineageBinding expected, CancellationToken cancellationToken = default);
}

/// <summary>Resolves an exact allowed source before and after reading its shared verified AEF overview.</summary>
public sealed class RunOverviewQueryService : IRunOverviewQueryService
{
    private const int MaxResponseBytes = 2 << 20;
    private readonly ConfiguredAefSelection? _selection;
    private readonly IAefRunOverviewReader? _reader;

    /// <summary>Creates a query capability without any source configuration.</summary>
    public RunOverviewQueryService() { }

    /// <summary>Only configured AEF roots authorize source reads.</summary>
    public RunOverviewQueryService(IEvidenceSourceLookup lookup, IAefRunOverviewReader reader, IEnumerable<EvidenceIndexRoot> roots)
    {
        _selection = new(lookup, roots);
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
    }

    /// <inheritdoc />
    public QueryResult<SelectedRunOverview> Read(string sourceId, LineageBinding expected, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_selection is null) return new(QueryState.NotConfigured, null, "not-configured");
        if (!Hash(sourceId) || expected is null || !Hash(expected.RunHash) || expected.IndexGeneration < 0 ||
            string.IsNullOrWhiteSpace(expected.IndexInstanceId) || expected.IndexInstanceId.Length > 256)
            return new(QueryState.InvalidRequest, null, "invalid-run-overview-request");
        try
        {
            var resolved = _selection.Resolve(sourceId, cancellationToken);
            if (resolved.Data is not { } source) return new(resolved.State, null, resolved.Code);
            if (new LineageBinding(source.Selection.InstanceId, source.Selection.Generation, source.RunHash) != expected)
                return new(QueryState.StaleCursor, null, "selection-changed");

            var overview = _reader!.Read(source.Directory, source.RunHash, cancellationToken);
            if (overview.RunHash != source.RunHash) return new(QueryState.Unavailable, null, "run-overview-identity-mismatch");
            var report = new SelectedRunOverview(sourceId, expected, overview);
            if (!QueryJsonBudget.Fits(report, MaxResponseBytes)) return new(QueryState.ResourceLimit, null, "run-overview-response-limit");

            var rechecked = _selection.Resolve(sourceId, cancellationToken);
            if (rechecked.Data != source) return new(QueryState.StaleCursor, null, "selection-changed");
            cancellationToken.ThrowIfCancellationRequested();
            return new(QueryState.Available, report, null);
        }
        catch (EvidenceIndexException error) when (error.Code is "size-limit" or "snapshot-limit" or "page-byte-limit")
        { return new(QueryState.ResourceLimit, null, "run-overview-limit"); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or FormatException or EvidenceIndexException)
        { return new(QueryState.Unavailable, null, "run-overview-unavailable"); }
    }

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}

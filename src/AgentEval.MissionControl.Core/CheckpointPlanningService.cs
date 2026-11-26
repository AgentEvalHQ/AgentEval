// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Checkpoints;
using AgentEval.Results.Requirements;
using AgentEval.Results.Signatures;

namespace AgentEval.MissionControl.Core;

/// <summary>An explicit index-bound adoption request. A null lane selects a comparison baseline only.</summary>
public sealed record PlanningEvidenceSelection(string SourceId, string? Lane, LineageBinding Binding);
/// <summary>An exact host-configured alias mapping. Configuration identity and a use-time guard establish authority, not index ordering.</summary>
public sealed record PlanningSubjectAlias(string SubjectRef, string RequestedVersion, CheckpointPlanningSubject ResolvedSubject);
/// <summary>Template identities, requested subject and finite selected evidence. No filesystem locations or credentials.</summary>
public sealed record CheckpointPlanningRequest(string TemplateId, string SubjectRef, string RequestedVersion,
    string CheckpointId, string PlanId, AefTime At, IReadOnlyList<PlanningEvidenceSelection> Evidence);

/// <summary>An immutable reviewed preview capability, scoped to its originating service and fixed subject resolution.</summary>
public sealed class SelectedPlanningPreview
{
    internal SelectedPlanningPreview(object owner, CheckpointPlanningRequest request, CheckpointPlanningSubject subject,
        string authorityDigest, CheckpointPlanningBundle bundle)
    { Owner = owner; Request = request; Subject = subject; AuthorityDigest = authorityDigest; Bundle = bundle; }
    internal object Owner { get; }
    internal CheckpointPlanningRequest Request { get; }
    /// <summary>The exact resolved subject, including the requested alias and resolution time when applicable.</summary>
    public CheckpointPlanningSubject Subject { get; }
    /// <summary>The host's explicit workspace/configuration identity.</summary>
    public string AuthorityDigest { get; }
    /// <summary>The immutable exact artifacts and detached explanatory report.</summary>
    public CheckpointPlanningBundle Bundle { get; }
}
/// <summary>Known durable save and postcommit context observation. A later changed context cannot erase a committed result.</summary>
public sealed record SelectedPlanningReceipt(CheckpointPlanningReceipt Receipt, bool ContextStillCurrent);

/// <summary>Shared checkpoint planning and immutable draft commands. No model execution or approval to spend.</summary>
public interface ICheckpointPlanningService
{
    /// <summary>Uses configured versioned templates and resolves aliases once. Captures bounded temporary snapshots, with no durable outputs, events, jobs or provider calls.</summary>
    QueryResult<SelectedPlanningPreview> Preview(CheckpointPlanningRequest request, CancellationToken cancellationToken = default);
    /// <summary>Reverifies the reviewed inputs and evidence under the store lock, then publishes without overwriting existing bytes.</summary>
    QueryResult<SelectedPlanningReceipt> Save(SelectedPlanningPreview preview, CancellationToken cancellationToken = default);
    /// <summary>Reopens exact configured-store bytes without inferring current evidence or trust.</summary>
    QueryResult<CheckpointPlanningBundle> Open(string checkpointId, string? expectedFingerprint = null, CancellationToken cancellationToken = default);
}

/// <summary>Composes existing source/root authority, snapshot planning, pure AEF production and a host-owned draft store.</summary>
public sealed class CheckpointPlanningService : ICheckpointPlanningService
{
    private readonly ConfiguredAefSelection? _selection;
    private readonly ICheckpointPlanningReader? _reader;
    private readonly ICheckpointPlanningStore? _store;
    private readonly Dictionary<string, CheckpointTemplate> _templates = new(StringComparer.Ordinal);
    private readonly PlanningSubjectAlias[] _aliases = [];
    private readonly RequirementCatalogue? _catalogue;
    private readonly TrustPolicy? _policy;
    private readonly string? _authority;
    private readonly Action<CancellationToken>? _guard;

    /// <summary>Creates an explicitly unconfigured capability.</summary>
    public CheckpointPlanningService() { }

    /// <summary>Explicit host configuration. Guard must recheck mutable template/catalogue/profile/alias/index authority, including during Save.</summary>
    public CheckpointPlanningService(IEvidenceSourceLookup lookup, IEnumerable<EvidenceIndexRoot> roots,
        IReadOnlyDictionary<string, CheckpointTemplate> templates, ICheckpointPlanningReader reader,
        ICheckpointPlanningStore store, string authorityDigest, Action<CancellationToken> checkAuthority,
        RequirementCatalogue? catalogue = null, TrustPolicy? policy = null, IReadOnlyList<PlanningSubjectAlias>? aliases = null)
    {
        ArgumentNullException.ThrowIfNull(templates); ArgumentNullException.ThrowIfNull(checkAuthority);
        if (templates.Count is < 1 or > 16 || templates.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Key.Length > 128 || p.Value is null) || !Hash(authorityDigest))
            throw Bad("invalid template configuration or authority digest");
        _selection = new(lookup, roots); _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _store = store ?? throw new ArgumentNullException(nameof(store)); _authority = authorityDigest; _guard = checkAuthority;
        _catalogue = catalogue; _policy = policy;
        foreach (var template in templates) _templates.Add(template.Key, template.Value);
        if (aliases is not null)
        {
            if (aliases.Count > 64 || aliases.Any(a => a.SubjectRef != a.ResolvedSubject.Ref || string.IsNullOrWhiteSpace(a.RequestedVersion) || a.RequestedVersion.Length > 256 ||
                a.ResolvedSubject.ResolvedFrom is not null || a.ResolvedSubject.ResolvedAt is not null) ||
                aliases.Select(a => (a.SubjectRef, a.RequestedVersion)).Distinct().Count() != aliases.Count) throw Bad("invalid configured subject aliases");
            _aliases = aliases.ToArray();
        }
    }

    /// <inheritdoc />
    public QueryResult<SelectedPlanningPreview> Preview(CheckpointPlanningRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_selection is null) return new(QueryState.NotConfigured, null, "not-configured");
        if (request is null || request.Evidence is null || !request.At.IsValid || request.Evidence.Count > 8 ||
            !Text(request.SubjectRef, 1024) || !Text(request.RequestedVersion, 256) || !Text(request.TemplateId, 128) ||
            !Text(request.CheckpointId, 1024) || !Text(request.PlanId, 1024))
            return new(QueryState.InvalidRequest, null, "invalid-planning-request");
        if (!_templates.ContainsKey(request.TemplateId)) return new(QueryState.NotFound, null, "planning-template-not-found");
        try
        {
            // Freeze the caller-owned list; resolution happens exactly once and is retained by the capability.
            var frozen = request with { Evidence = Array.AsReadOnly(request.Evidence.ToArray()) };
            var alias = _aliases.SingleOrDefault(a => a.SubjectRef == request.SubjectRef && a.RequestedVersion == request.RequestedVersion);
            var subject = alias is null ? new CheckpointPlanningSubject { Ref = request.SubjectRef, Version = request.RequestedVersion } :
                alias.ResolvedSubject with { ResolvedFrom = request.RequestedVersion, ResolvedAt = request.At };
            _guard!(cancellationToken);
            var bundle = Build(frozen, subject, cancellationToken); _guard(cancellationToken);
            return new(QueryState.Available, new(this, frozen, subject, _authority!, bundle), null);
        }
        catch (PlanningRefusal error) { return new(error.State, null, error.Code); }
        catch (Exception error) when (Failure(error) is not null) { var failure = Failure(error)!.Value; return new(failure.State, null, failure.Code); }
    }

    /// <inheritdoc />
    public QueryResult<SelectedPlanningReceipt> Save(SelectedPlanningPreview preview, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_selection is null) return new(QueryState.NotConfigured, null, "not-configured");
        if (preview is null || !ReferenceEquals(preview.Owner, this) || preview.AuthorityDigest != _authority)
            return new(QueryState.InvalidRequest, null, "invalid-planning-preview");
        try
        {
            void Guard(CancellationToken token)
            {
                _guard!(token); var current = Build(preview.Request, preview.Subject, token);
                if (current.Fingerprint != preview.Bundle.Fingerprint) throw new PlanningRefusal(QueryState.StaleCursor, "planning-input-changed");
                _guard(token);
            }
            var receipt = _store!.Save(preview.Bundle, Guard, cancellationToken);
            var current = false;
            try { _guard!(CancellationToken.None); _ = Resolve(preview.Request.Evidence, CancellationToken.None); current = true; }
            catch (Exception error) when (error is PlanningRefusal || Failure(error) is not null) { }
            return new(QueryState.Available, new(receipt, current), null);
        }
        catch (PlanningRefusal error) { return new(error.State, null, error.Code); }
        catch (Exception error) when (Failure(error) is not null) { var failure = Failure(error)!.Value; return new(failure.State, null, failure.Code); }
    }

    /// <inheritdoc />
    public QueryResult<CheckpointPlanningBundle> Open(string checkpointId, string? expectedFingerprint = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_store is null) return new(QueryState.NotConfigured, null, "not-configured");
        if (!Text(checkpointId, 1024) || expectedFingerprint is not null && !Hash(expectedFingerprint)) return new(QueryState.InvalidRequest, null, "invalid-planning-identity");
        try
        {
            _guard!(cancellationToken); var bundle = _store.Open(checkpointId, cancellationToken); _guard(cancellationToken);
            if (expectedFingerprint is not null && bundle.Fingerprint != expectedFingerprint) return new(QueryState.StaleCursor, null, "planning-draft-changed");
            return new(QueryState.Available, bundle, null);
        }
        catch (PlanningRefusal error) { return new(error.State, null, error.Code); }
        catch (Exception error) when (Failure(error) is not null) { var failure = Failure(error)!.Value; return new(failure.State, null, failure.Code); }
    }

    private CheckpointPlanningBundle Build(CheckpointPlanningRequest request, CheckpointPlanningSubject subject, CancellationToken token)
    {
        var before = Resolve(request.Evidence, token);
        var bundle = _reader!.Preview(_templates[request.TemplateId], subject, request.CheckpointId, request.PlanId,
            _catalogue, before.Select(s => new PlanningRunSelection(s.Wanted.SourceId, s.Wanted.Lane, s.Resolved.Directory, s.Resolved.RunHash,
                s.Wanted.Binding.IndexInstanceId, s.Wanted.Binding.IndexGeneration)).ToArray(), request.At, _policy, token, _authority, request.TemplateId);
        var after = Resolve(request.Evidence, token);
        if (!before.Select(s => s.Resolved).SequenceEqual(after.Select(s => s.Resolved))) throw new PlanningRefusal(QueryState.StaleCursor, "selection-changed");
        return bundle;
    }
    private (PlanningEvidenceSelection Wanted, ResolvedAefSelection Resolved)[] Resolve(IReadOnlyList<PlanningEvidenceSelection> evidence, CancellationToken token)
    {
        var result = new List<(PlanningEvidenceSelection, ResolvedAefSelection)>(); string? instance = null; long? generation = null;
        foreach (var wanted in evidence)
        {
            if (wanted is null || !Hash(wanted.SourceId) || wanted.Binding is null) throw new PlanningRefusal(QueryState.InvalidRequest, "invalid-planning-selection");
            var found = _selection!.Resolve(wanted.SourceId, token);
            if (found.Data is not { } selected) throw new PlanningRefusal(found.State, found.Code!);
            if (wanted.Binding != new LineageBinding(selected.Selection.InstanceId, selected.Selection.Generation, selected.RunHash) ||
                instance is not null && (instance != selected.Selection.InstanceId || generation != selected.Selection.Generation))
                throw new PlanningRefusal(QueryState.StaleCursor, "selection-changed");
            instance = selected.Selection.InstanceId; generation = selected.Selection.Generation; result.Add((wanted, selected));
        }
        return result.ToArray();
    }
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
    private static bool Text(string? value, int length) => !string.IsNullOrWhiteSpace(value) && value.Length <= length && !value.Any(char.IsControl);
    private static (QueryState State, string Code)? Failure(Exception error) => error switch
    {
        FormatException or ArgumentException => (QueryState.InvalidRequest, "invalid-planning-input"),
        EvidenceIndexException index => (index.Code.Contains("limit", StringComparison.Ordinal) ? QueryState.ResourceLimit :
            index.Code.Contains("changed", StringComparison.Ordinal) ? QueryState.StaleCursor : QueryState.Unavailable, "planning-" + index.Code),
        IOException or UnauthorizedAccessException => (QueryState.Unavailable, "planning-storage-or-evidence-unavailable"),
        _ => null
    };
    private static ArgumentException Bad(string actual) => new("Expected: explicit bounded planning configuration and current host authority. Actual: " + actual +
        ". Suggestions: configure templates, aliases and a dedicated store explicitly. Because: planning must never infer access or version authority.");
    private sealed class PlanningRefusal(QueryState state, string code) : Exception
    { internal QueryState State { get; } = state; internal string Code { get; } = code; }
}

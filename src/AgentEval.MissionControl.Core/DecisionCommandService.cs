// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Requirements;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.MissionControl.Core;

/// <summary>Exact selected source, index revision, declared subject/version and effective view time.</summary>
public sealed record DecisionSourceSelection(string SourceId, LineageBinding Binding, RequirementSubject Subject, AefTime At);
/// <summary>A proposed decision bound to the full snapshot the user inspected, including existing overlays.</summary>
public sealed record DecisionPreviewRequest(DecisionSourceSelection Selection, string SnapshotDigest, AefDecisionIntent Intent);
/// <summary>Path-free native preview. The immutable journal capability remains local to its originating service.</summary>
public sealed record SelectedDecisionPreview(DecisionSourceSelection Selection, AefDecisionPreview Preview);
/// <summary>A committed decision remains reportable even when the index changes immediately afterward.</summary>
public sealed record SelectedDecisionReceipt(DecisionSourceSelection Selection, AefDecisionReceipt Receipt, bool SourceStillCurrent);

/// <summary>Explicit local authoring under configured roots. Constructing or previewing this capability never edits source evidence or indexes.</summary>
public interface IDecisionCommandService
{
    /// <summary>Refuses mismatched subject/version/index/snapshot or an unknown configured requirement; never selects a latest run.</summary>
    QueryResult<SelectedDecisionPreview> Preview(DecisionPreviewRequest request, CancellationToken cancellationToken = default);
    /// <summary>Records only the immutable reviewed intent, rechecking source authority inside the shared append/seal transaction.</summary>
    QueryResult<SelectedDecisionReceipt> Record(SelectedDecisionPreview preview, CancellationToken cancellationToken = default);
}

/// <summary>Composes existing configured source resolution, sealed identity and shared journal transactions.</summary>
public sealed class DecisionCommandService : IDecisionCommandService
{
    private readonly ConfiguredAefSelection? _selection;
    private readonly ISuiteIdentityReader? _identity;
    private readonly IAefDecisionJournal? _journal;
    private readonly HashSet<string> _requirements = new(StringComparer.Ordinal);
    private readonly string? _catalogueDigest;

    /// <summary>Creates an unconfigured capability without storage discovery or writes.</summary>
    public DecisionCommandService() { }
    /// <summary>Only host configuration grants source access. Signing and trust are configured on the injected journal.</summary>
    public DecisionCommandService(IEvidenceSourceLookup lookup, ISuiteIdentityReader identity, IAefDecisionJournal journal,
        IEnumerable<EvidenceIndexRoot> roots, RequirementCatalogue? catalogue = null)
    {
        _selection = new(lookup, roots); _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal)); _catalogueDigest = catalogue?.Digest;
        if (catalogue is not null) _requirements = catalogue.Requirements.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public QueryResult<SelectedDecisionPreview> Preview(DecisionPreviewRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_selection is null) return new(QueryState.NotConfigured, null, "not-configured");
        if (request is null || !Valid(request.Selection) || !Hash(request.SnapshotDigest) || request.Intent is null)
            return new(QueryState.InvalidRequest, null, "invalid-decision-request");
        try
        {
            Requirement(request.Intent);
            var source = Resolve(request.Selection, cancellationToken);
            var preview = _journal!.Preview(source.Directory, request.Intent,
                new(source.RunHash, request.SnapshotDigest), Scope(request.Selection), cancellationToken);
            _ = Resolve(request.Selection, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new(QueryState.Available, new(request.Selection, preview), null);
        }
        catch (SelectionRefusal error) { return new(error.State, null, error.Code); }
        catch (AefDecisionException error) { var refusal = Refusal(error); return new(refusal.State, null, refusal.Code); }
        catch (EvidenceIndexException) { return new(QueryState.Unavailable, null, "decision-source-unavailable"); }
        catch (FormatException) { return new(QueryState.Unavailable, null, "invalid-decision-evidence"); }
        catch (IOException) { return new(QueryState.Unavailable, null, "decision-source-unavailable"); }
        catch (UnauthorizedAccessException) { return new(QueryState.Unavailable, null, "decision-source-unavailable"); }
    }

    /// <inheritdoc />
    public QueryResult<SelectedDecisionReceipt> Record(SelectedDecisionPreview preview, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_selection is null) return new(QueryState.NotConfigured, null, "not-configured");
        if (preview is null || !Valid(preview.Selection) || preview.Preview is null || preview.Preview.Scope != Scope(preview.Selection))
            return new(QueryState.InvalidRequest, null, "invalid-decision-preview");
        try
        {
            Requirement(preview.Preview.Intent);
            var source = Resolve(preview.Selection, cancellationToken);
            var receipt = _journal!.Record(source.Directory, preview.Preview, token => { _ = Resolve(preview.Selection, token); }, cancellationToken);
            // Publication has already happened. A stale/unavailable index must not erase that fact or invite a retry.
            var current = false;
            try { _ = Resolve(preview.Selection, CancellationToken.None); current = true; }
            catch (Exception error) when (error is SelectionRefusal or EvidenceIndexException or IOException or UnauthorizedAccessException or FormatException) { }
            return new(QueryState.Available, new(preview.Selection, receipt, current), null);
        }
        catch (SelectionRefusal error) { return new(error.State, null, error.Code); }
        catch (AefDecisionException error) { var refusal = Refusal(error); return new(refusal.State, null, refusal.Code); }
        catch (EvidenceIndexException) { return new(QueryState.Unavailable, null, "decision-source-unavailable"); }
        catch (FormatException) { return new(QueryState.Unavailable, null, "invalid-decision-evidence"); }
        catch (IOException) { return new(QueryState.Unavailable, null, "decision-source-unavailable"); }
        catch (UnauthorizedAccessException) { return new(QueryState.Unavailable, null, "decision-source-unavailable"); }
    }

    private ResolvedAefSelection Resolve(DecisionSourceSelection wanted, CancellationToken token)
    {
        var selected = _selection!.Resolve(wanted.SourceId, token);
        if (selected.Data is not { } source) throw new SelectionRefusal(selected.State, selected.Code!);
        CheckBinding(wanted, source);
        var identity = _identity!.Read(source.Directory, source.RunHash);
        if (identity.RunHash != source.RunHash || identity.SubjectRef != wanted.Subject.Ref || identity.SubjectVersion != wanted.Subject.Version)
            throw new SelectionRefusal(QueryState.InvalidRequest, "decision-subject-mismatch");
        var after = _selection.Resolve(wanted.SourceId, token);
        if (after.Data is not { } current) throw new SelectionRefusal(after.State, after.Code!);
        CheckBinding(wanted, current);
        if (source.Selection.Source != current.Selection.Source) throw new SelectionRefusal(QueryState.StaleCursor, "selection-changed");
        return current;
    }
    private static void CheckBinding(DecisionSourceSelection wanted, ResolvedAefSelection source)
    {
        if (wanted.Binding != new LineageBinding(source.Selection.InstanceId, source.Selection.Generation, source.RunHash))
            throw new SelectionRefusal(QueryState.StaleCursor, "selection-changed");
    }
    private void Requirement(AefDecisionIntent intent)
    {
        if (intent.Target?.Requirement is { } target && !_requirements.Contains(target))
            throw new SelectionRefusal(QueryState.NotFound, "decision-requirement-not-found");
    }
    private string Scope(DecisionSourceSelection selection) => "decision-source/1:" + QueryReportJson.Digest(new
    {
        selection.SourceId, selection.Binding, subjectRef = selection.Subject.Ref, subjectVersion = selection.Subject.Version,
        at = selection.At.ToString(), catalogueDigest = _catalogueDigest
    });
    private static bool Valid(DecisionSourceSelection? selection) => selection is not null && Hash(selection.SourceId) &&
        selection.At.IsValid && selection.Binding is { IndexInstanceId.Length: > 0 and <= 256, IndexGeneration: >= 0 } binding && Hash(binding.RunHash) &&
        selection.Subject is { Ref.Length: > 0 and <= 1024, Version.Length: > 0 and <= 1024 };
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
    private static (QueryState State, string Code) Refusal(AefDecisionException error) => error.WriteMayHaveOccurred
        ? (QueryState.Unavailable, "decision-write-incomplete") : error.Code switch
        {
            "snapshot-changed" or "expired-preview" or "authority-changed" => (QueryState.StaleCursor, "decision-" + error.Code),
            "invalid-input" or "target-not-found" or "preview-mismatch" => (QueryState.InvalidRequest, "decision-" + error.Code),
            "capture-limit" or "journal-capacity" => (QueryState.ResourceLimit, "decision-" + error.Code),
            "writer-busy" => (QueryState.Unavailable, "decision-writer-busy"),
            _ => (QueryState.Unavailable, "decision-journal-unavailable")
        };
    private sealed class SelectionRefusal(QueryState state, string code) : Exception
    {
        internal QueryState State { get; } = state;
        internal string Code { get; } = code;
    }
}

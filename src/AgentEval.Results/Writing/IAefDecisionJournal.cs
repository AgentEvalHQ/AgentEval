// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

namespace AgentEval.Results.Writing;

/// <summary>A bounded local human decision. It never edits a sealed result or producer gate.</summary>
public sealed record AefDecisionIntent
{
    /// <summary>One of approve, reject, override, adjudicate, acknowledge, accept_baseline or waive.</summary>
    public required AefOverlayKind Kind { get; init; }
    /// <summary>Exact run, result or external requirement target; blob actions belong to separate privacy workflows.</summary>
    public required AefOverlayTarget Target { get; init; }
    /// <summary>Stable opaque identity, at most 256 characters; local input is not team authentication.</summary>
    public required string Identity { get; init; }
    /// <summary>Explicit reason, at most 4096 characters, required for every local decision.</summary>
    public required string Reason { get; init; }
    /// <summary>Only override/adjudicate may supply a non-pending effective state.</summary>
    public AefState? State { get; init; }
    /// <summary>Only waive supplies an expiry; it must remain in the future when recorded.</summary>
    public AefTime? Expires { get; init; }
}

/// <summary>Optional exact evidence/policy constraints for an explicitly selected local run.</summary>
public sealed record AefDecisionExpected(string? RunHash = null, string? SnapshotDigest = null, string? PolicyDigest = null);

/// <summary>
/// An immutable, short-lived in-process preview capability. Only its originating journal can record it.
/// Serialization is for display, not a portable authorization token. Creating it never changes the source journal.
/// </summary>
public sealed class AefDecisionPreview
{
    internal AefDecisionPreview(object owner, string directoryKey, AefDecisionIntent intent, string runId,
        string runHash, string snapshotDigest, string policyDigest, string? signerKeyId, bool keyTrusted,
        DateTimeOffset previewedAt, string? scope, int nextBatch, bool? expectedWaiverAuthority)
    {
        Owner = owner; DirectoryKey = directoryKey; Intent = intent; RunId = runId; RunHash = runHash;
        SnapshotDigest = snapshotDigest; PolicyDigest = policyDigest; SignerKeyId = signerKeyId;
        SigningKeyTrusted = keyTrusted; Created = previewedAt; ExpiresAt = previewedAt.AddMinutes(5);
        Scope = scope; NextBatch = nextBatch; ExpectedRequirementWaiverAuthorized = expectedWaiverAuthority;
    }
    internal object Owner { get; }
    internal string DirectoryKey { get; }
    internal DateTimeOffset Created { get; }
    internal DateTimeOffset ExpiresAt { get; }
    /// <summary>Immutable action/target/reason/identity the user is reviewing.</summary>
    public AefDecisionIntent Intent { get; }
    /// <summary>Exact sealed run identifier.</summary>
    public string RunId { get; }
    /// <summary>Exact base seal hash; overlays never replace it.</summary>
    public string RunHash { get; }
    /// <summary>Digest of all captured ordinary evidence files, including the current overlay journal.</summary>
    public string SnapshotDigest { get; }
    /// <summary>Normalized caller-configured trust policy digest.</summary>
    public string PolicyDigest { get; }
    /// <summary>Configured signing key identifier only; no key material or key-file path.</summary>
    public string? SignerKeyId { get; }
    /// <summary>Whether the configured policy associates that signing key with the declared identity.</summary>
    public bool SigningKeyTrusted { get; }
    /// <summary>What the event will claim. A signed claim alone does not establish verified identity.</summary>
    public string ClaimedAssurance => SignerKeyId is null ? "self-attested" : "signed";
    /// <summary>Predicted reader assurance if the proposed batch signs and verifies successfully.</summary>
    public string ExpectedVerifiedAssurance => SigningKeyTrusted ? "signed" : "self-attested";
    /// <summary>Predicted scoped requirement-waiver authority if signing succeeds; null for other actions/targets.</summary>
    public bool? ExpectedRequirementWaiverAuthorized { get; }
    /// <summary>UTC preview creation time. The event timestamp is assigned on explicit Record.</summary>
    public string PreviewedAt => AefTime.FromDateTimeOffset(Created).ToString();
    /// <summary>UTC deadline; an expired preview must be replaced explicitly.</summary>
    public string ValidUntil => AefTime.FromDateTimeOffset(ExpiresAt).ToString();
    /// <summary>Opaque, bounded host binding (for example exact source/index/subject/view); no storage authority is inferred from it.</summary>
    public string? Scope { get; }
    /// <summary>Expected next batch number at this snapshot.</summary>
    public int NextBatch { get; }
}

/// <summary>A verified recorded event, with original evidence and reader-assessed identity kept distinct.</summary>
public sealed record AefDecisionReceipt(string EventId, string RunId, string RunHash, string SnapshotBefore,
    string SnapshotAfter, string Kind, string At, int Batch, string SealPath, string ClaimedAssurance,
    string VerifiedAssurance, bool? RequirementWaiverAuthorized);

/// <summary>
/// Shared local preview/append/seal transaction used by CLI and native hosts. Cooperating writers serialize by
/// canonical directory within the operating-system named-mutex namespace. Storage ownership remains required;
/// arbitrary external editors and direct low-level writers do not participate in that lock.
/// </summary>
public interface IAefDecisionJournal
{
    /// <summary>Verifies bounded owned bytes and returns a five-minute preview without changing evidence or creating an overlay.</summary>
    AefDecisionPreview Preview(string directory, AefDecisionIntent intent, AefDecisionExpected? expected = null,
        string? scope = null, CancellationToken cancellationToken = default);
    /// <summary>
    /// Rechecks snapshot, intent, expiry, signer and host authority, then appends/seals once. The optional host guard
    /// runs inside the writer lock before the last source verification. Cancellation is honored before the first
    /// append; after that point verification completes without automatic retry or journal repair.
    /// </summary>
    AefDecisionReceipt Record(string directory, AefDecisionPreview preview,
        Action<CancellationToken>? recheckAuthority = null, CancellationToken cancellationToken = default);
}

/// <summary>A path-free refusal. A possible partial write requires explicit inspection rather than automatic retry.</summary>
public sealed class AefDecisionException : IOException
{
    internal AefDecisionException(string code, bool writeMayHaveOccurred = false) : base(
        $"Expected: an unchanged, intact local decision preview and writable sealed journal. Actual: {code}. " +
        "Suggestions: inspect the exact run and journal before creating a new preview. Because: local decisions never repair, retarget or retry evidence implicitly.")
    { Code = code; WriteMayHaveOccurred = writeMayHaveOccurred; }
    /// <summary>Stable content-free code, separate from an evaluation verdict.</summary>
    public string Code { get; }
    /// <summary>True when an append may have started; inspect retained journal bytes before any retry.</summary>
    public bool WriteMayHaveOccurred { get; }
}

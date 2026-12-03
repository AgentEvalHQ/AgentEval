// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Results.Ingestion;
using AgentEval.Results.Integrity;
using AgentEval.Results.Json;
using AgentEval.Results.Requirements;
using AgentEval.Results.Runs;
using AgentEval.Results.Schemas;
using AgentEval.Results.Signatures;

namespace AgentEval.Results.Writing;

/// <summary>Bounded local decision transactions over the existing verifier, owned snapshots, overlay writer and effective view.</summary>
public sealed class AefDecisionJournal : IAefDecisionJournal
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly object _owner = new();
    private readonly TrustPolicy _policy;
    private readonly IAefSigner? _signer;
    private readonly TimeProvider _clock;
    private readonly AefStagingOptions _limits;

    /// <summary>Host-configured signing/trust is never supplied by a decision request. The caller owns the signer lifecycle.</summary>
    public AefDecisionJournal(TrustPolicy? policy = null, IAefSigner? signer = null,
        TimeProvider? clock = null, AefStagingOptions? limits = null)
    {
        _policy = TrustPolicy.Parse(Encoding.UTF8.GetBytes((policy ?? TrustPolicy.Empty).ToJson().ToJsonString()));
        _signer = signer; _clock = clock ?? TimeProvider.System; _limits = limits ?? new(); _limits.Validate();
    }

    /// <inheritdoc />
    public AefDecisionPreview Preview(string directory, AefDecisionIntent intent, AefDecisionExpected? expected = null,
        string? scope = null, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = _clock.GetUtcNow(); Validate(intent, now);
            if (scope is { Length: > 4096 } || scope is not null && (!Unicode(scope) || scope.Any(char.IsControl)) ||
                expected is not null && new[] { expected.RunHash, expected.SnapshotDigest, expected.PolicyDigest }.Any(x => x is not null && !Hash(x)))
                throw Refuse("invalid-input");
            var state = Capture(directory, intent, now, cancellationToken);
            if (state.Batches >= AefOverlayWriter.MaxBatches) throw Refuse("journal-capacity");
            var policy = RequirementEvidenceReader.PolicyDigest(_policy);
            if (expected?.RunHash is { } run && run != state.RunHash ||
                expected?.SnapshotDigest is { } snapshot && snapshot != state.Digest ||
                expected?.PolicyDigest is { } trust && trust != policy) throw Refuse("snapshot-changed");
            cancellationToken.ThrowIfCancellationRequested();
            var trusted = KeyTrusted(intent.Identity);
            bool? waiverAuthority = intent.Kind == AefOverlayKind.Waive && intent.Target.Requirement is { } requirement
                ? trusted && _policy.Allows(intent.Identity, RequirementEvidenceReader.WaivePermission(requirement)) : null;
            return new(_owner, DirectoryKey(directory), intent, state.RunId, state.RunHash, state.Digest, policy,
                _signer?.KeyId, trusted, now, scope, state.Batches + 1, waiverAuthority);
        }
        catch (AefDecisionException) { throw; }
        catch (AefSnapshotException error) { throw Refuse(error.Code.Contains("limit", StringComparison.Ordinal) ? "capture-limit" : "invalid-evidence"); }
        catch (AefStagingException error) { throw Refuse(error.Code == "limit" ? "capture-limit" : "invalid-evidence"); }
        catch (Exception error) when (StorageOrInput(error)) { throw Refuse("input-or-storage-unavailable"); }
    }

    /// <inheritdoc />
    public AefDecisionReceipt Record(string directory, AefDecisionPreview preview,
        Action<CancellationToken>? recheckAuthority = null, CancellationToken cancellationToken = default)
    {
        var attempted = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (preview is null || !ReferenceEquals(preview.Owner, _owner) || preview.DirectoryKey != DirectoryKey(directory))
                throw Refuse("preview-mismatch");
            var now = _clock.GetUtcNow();
            if (now < preview.Created || now >= preview.ExpiresAt) throw Refuse("expired-preview");
            Validate(preview.Intent, now);
            if (preview.SignerKeyId != _signer?.KeyId || preview.PolicyDigest != RequirementEvidenceReader.PolicyDigest(_policy))
                throw Refuse("authority-changed");
            using var mutex = new Mutex(false, "AgentEval_AefDecision_" + preview.DirectoryKey);
            var held = false;
            try
            {
                try { held = mutex.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
                if (!held) throw Refuse("writer-busy");
                Check(preview, Capture(directory, preview.Intent, now, cancellationToken));
                recheckAuthority?.Invoke(cancellationToken);
                // A guard may have observed/reconfigured a source. Verify again immediately before append.
                var writer = AefOverlayWriter.Open(directory);
                Check(preview, Capture(directory, preview.Intent, now, cancellationToken));
                if (writer.RunId != preview.RunId || writer.RunHash != preview.RunHash || writer.Batches + 1 != preview.NextBatch || writer.UnsealedBytesAtOpen != 0)
                    throw Refuse("snapshot-changed");
                now = _clock.GetUtcNow();
                if (now < preview.Created || now >= preview.ExpiresAt) throw Refuse("expired-preview");
                Validate(preview.Intent, now);
                if (preview.SignerKeyId != _signer?.KeyId) throw Refuse("authority-changed");
                cancellationToken.ThrowIfCancellationRequested();
                attempted = true;
                var at = AefTime.FromDateTimeOffset(now);
                var eventId = writer.Append(Event(preview.Intent, at));
                AefSealedBatch batch;
                if (_signer is null) batch = writer.SealBatch();
                else { lock (_signer) batch = writer.SealBatch(_signer); }
                // A cancellation or later read failure must not hide a possible committed event.
                var after = Capture(directory, preview.Intent, now, CancellationToken.None, eventId);
                if (after.RunHash != preview.RunHash || after.RunId != preview.RunId || after.Batches != batch.Number)
                    throw Refuse("write-incomplete", true);
                var assurance = after.Assurance.Single(a => a.Event == eventId).Shown;
                bool? authorized = preview.Intent.Kind == AefOverlayKind.Waive && preview.Intent.Target.Requirement is { } requirement
                    ? assurance == "signed" && _policy.Allows(preview.Intent.Identity, RequirementEvidenceReader.WaivePermission(requirement)) : null;
                return new(eventId, writer.RunId, writer.RunHash, preview.SnapshotDigest, after.Digest,
                    AefNames.Of(preview.Intent.Kind), at.ToString(), batch.Number, batch.SealPath, preview.ClaimedAssurance, assurance, authorized);
            }
            finally { if (held) mutex.ReleaseMutex(); }
        }
        catch (AefDecisionException error) when (attempted && !error.WriteMayHaveOccurred) { throw Refuse("write-incomplete", true); }
        catch (AefDecisionException) { throw; }
        // Signer implementations may throw their own exception types. Once append
        // started, every managed failure has an uncertain-write outcome.
        catch (Exception) when (attempted)
        { throw Refuse("write-incomplete", true); }
        catch (AefSnapshotException error) { throw Refuse(error.Code.Contains("limit", StringComparison.Ordinal) ? "capture-limit" : "invalid-evidence"); }
        catch (AefStagingException error) { throw Refuse(error.Code == "limit" ? "capture-limit" : "invalid-evidence"); }
        catch (Exception error) when (StorageOrInput(error)) { throw Refuse("input-or-storage-unavailable"); }
    }

    private Snapshot Capture(string directory, AefDecisionIntent intent, DateTimeOffset now, CancellationToken token, string? recordedEvent = null)
    {
        using var owned = AefOwnedSnapshot.Capture(directory, _limits, token);
        var folder = AefRunFolder.Open(owned.FullName);
        var verified = AefRunVerifier.Verify(folder, new AefVerifyOptions { Policy = _policy });
        if (verified.Outcome != AefOutcome.Intact) throw Refuse("invalid-evidence");
        var documents = AefRunDocuments.Read(folder);
        var writer = AefOverlayWriter.Open(owned.FullName);
        if (writer.UnsealedBytesAtOpen != 0) throw Refuse("unsealed-journal");
        if (intent.Target.Result is { } result && documents.ResultIds?.Contains(result) != true) throw Refuse("target-not-found");
        if (AefSchemas.Writer.Validate("overlay-event", Event(intent, AefTime.FromDateTimeOffset(now)).ToJson("ov_preview", writer.RunId, writer.RunHash)) is not null)
            throw Refuse("invalid-input");
        token.ThrowIfCancellationRequested();
        var chain = OverlayChain.Verify(folder, documents);
        if (recordedEvent is not null)
        {
            var actual = chain.VerifiedEvents.SingleOrDefault(e => AefNode.String(e.Event?["eventId"]) == recordedEvent)?.Event;
            var expected = Event(intent, AefTime.FromDateTimeOffset(now)).ToJson(recordedEvent, writer.RunId, writer.RunHash);
            if (!JsonNode.DeepEquals(actual, expected)) throw Refuse("write-incomplete", true);
        }
        var assurance = EffectiveView.Compute(folder, documents, chain, AefTime.FromDateTimeOffset(now), _policy).Assurance.ToArray();
        return new(writer.RunId, writer.RunHash, AefRunFinalizer.SnapshotDigest(folder, token), writer.Batches, assurance);
    }

    private AefOverlayEvent Event(AefDecisionIntent intent, AefTime at) => new()
    {
        Kind = intent.Kind, Target = intent.Target, Reason = intent.Reason, State = intent.State, Expires = intent.Expires,
        By = new(intent.Identity, _signer is null ? AefAssurance.SelfAttested : AefAssurance.Signed), At = at
    };

    private bool KeyTrusted(string identity) => _signer is not null &&
        _policy.Keys.Any(k => k.Identity == identity && k.KeyId == _signer.KeyId);

    private static void Check(AefDecisionPreview preview, Snapshot actual)
    {
        if (preview.RunId != actual.RunId || preview.RunHash != actual.RunHash || preview.SnapshotDigest != actual.Digest || preview.NextBatch != actual.Batches + 1)
            throw Refuse("snapshot-changed");
    }

    private static void Validate(AefDecisionIntent? intent, DateTimeOffset now)
    {
        if (intent is null || intent.Target is null || intent.Kind is not (AefOverlayKind.Approve or AefOverlayKind.Reject or AefOverlayKind.Override or
            AefOverlayKind.Adjudicate or AefOverlayKind.Acknowledge or AefOverlayKind.AcceptBaseline or AefOverlayKind.Waive) ||
            !Text(intent.Identity, 256) || intent.Identity.Any(char.IsControl) || !Text(intent.Reason, 4096) ||
            intent.Reason.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) || intent.Target.Blob is not null ||
            intent.Target.Result is { } result && (!Text(result, 1024) || result.Any(char.IsControl)) ||
            intent.Target.Requirement is { } requirement && (!Text(requirement, 1024) || requirement.Any(char.IsControl)) ||
            intent.Target.Result is not null && intent.Target.Requirement is not null) throw Refuse("invalid-input");
        if (intent.Kind == AefOverlayKind.Waive)
        {
            if ((intent.Target.Result is null) == (intent.Target.Requirement is null) || intent.Expires is not { IsValid: true } expires || expires <= AefTime.FromDateTimeOffset(now))
                throw Refuse("invalid-input");
        }
        else if (intent.Expires is not null) throw Refuse("invalid-input");
        if (intent.Kind is AefOverlayKind.Override or AefOverlayKind.Adjudicate)
        {
            if (intent.Target.Result is null || intent.State is null or AefState.Pending || !Enum.IsDefined(intent.State.Value)) throw Refuse("invalid-input");
        }
        else if (intent.State is not null) throw Refuse("invalid-input");
    }

    private static bool Text(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max && Unicode(value);
    private static bool Unicode(string value)
    {
        try { _ = StrictUtf8.GetByteCount(value); return true; }
        catch (EncoderFallbackException) { return false; }
    }
    private static bool Hash(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
    private static string DirectoryKey(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) throw Refuse("invalid-input");
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))).ToLowerInvariant();
    }
    private static bool StorageOrInput(Exception error) => error is ArgumentException or IOException or UnauthorizedAccessException or FormatException or NotSupportedException or CryptographicException;
    private static AefDecisionException Refuse(string code, bool attempted = false) => new(code, attempted);
    private sealed record Snapshot(string RunId, string RunHash, string Digest, int Batches, IReadOnlyList<EffectiveAssurance> Assurance);
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Results;
using AgentEval.Results.Ingestion;
using AgentEval.Results.Integrity;
using AgentEval.Results.Requirements;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;

namespace AgentEval.Indexing;

/// <summary>One sealed result and its verified effective state; overlay effects never rewrite sealed JSON.</summary>
public sealed record VerifiedResultDetail(string RunHash, string SnapshotDigest, string PolicyDigest, string At,
    string ResultId, string SealedJson, string SealedState, string EffectiveState, string? OverrideEvent,
    ImmutableArray<EffectiveReview> Reviews, ImmutableArray<EffectiveAssurance> Assurance, int UnsealedEvents)
{
    /// <summary>State/review effects use declared historical time; authorized privacy redactions remain current.</summary>
    public string OverlayView => EffectiveView.HistoricalProjection;
    /// <summary>Verified override, adjudication and review events for this result or its run, in file order.</summary>
    public ImmutableArray<VerifiedDecisionEvent> Decisions { get; init; } = [];
    /// <summary>At most 32 cited content references; local text is capped at 64 KiB each and 256 KiB in total.</summary>
    public ImmutableArray<VerifiedEvidenceContent> Content { get; init; } = [];
    /// <summary>The exact number of additional cited references omitted by the content-item limit; never implicit completeness.</summary>
    public int OmittedContentItems { get; init; }
    /// <summary>Direct recorded judge reasoning, sharing the cited-content 64 KiB item / 256 KiB total text budgets and privacy rules.</summary>
    public VerifiedJudgeReasoning? Reasoning { get; init; }
    /// <summary>Explicit captured expected/observed tool evidence and bounded shared occurrence alignment; null when never declared.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public VerifiedToolSequence? ToolSequence { get; init; }
}
/// <summary>A verified decision declaration, retaining superseded events and independently established assurance.</summary>
/// <param name="Line">One-based line in the verified overlay event file, not timestamp order.</param>
/// <param name="Event">Exact event identifier.</param>
/// <param name="Kind">Override, adjudicate, approve or reject.</param>
/// <param name="Target">Result identifier or run.</param>
/// <param name="At">Declared event timestamp, preserved exactly.</param>
/// <param name="Identity">Declared identity; not by itself proof of authority.</param>
/// <param name="Assurance">Assurance established by the verifier.</param>
/// <param name="State">Declared replacement state, absent for reviews.</param>
/// <param name="Reason">Declared decision reason.</param>
/// <param name="Current">Whether this event supplies the current effective state or review for its target.</param>
public sealed record VerifiedDecisionEvent(int Line, string Event, string Kind, string Target, string At,
    string Identity, string Assurance, string? State, string? Reason, bool Current);
/// <summary>Reads exact result detail from a bounded owned copy, including verified overlay effects.</summary>
public interface IAefResultDetailReader
{
    /// <summary>Returns null only when the result is absent from intact selected evidence. Directory is server configuration, never remote input.</summary>
    VerifiedResultDetail? Read(string directory, string expectedRunHash, string resultId, AefTime at,
        TrustPolicy? policy = null, CancellationToken cancellationToken = default);
}

/// <summary>Shares bounded snapshot capture with indexing and retains the original result alongside overlay-derived state.</summary>
public sealed class AefResultDetailReader : IAefResultDetailReader
{
    private readonly AefStagingOptions _limits;
    /// <summary>Uses the existing finite AEF file/byte capture limits; result responses additionally cap text at 2 MiB.</summary>
    public AefResultDetailReader(AefStagingOptions? limits = null) { _limits = limits ?? new(); _limits.Validate(); }

    /// <inheritdoc />
    public VerifiedResultDetail? Read(string directory, string expectedRunHash, string resultId, AefTime at,
        TrustPolicy? policy = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!at.IsValid || string.IsNullOrWhiteSpace(resultId) || resultId.Length > 1024 ||
            expectedRunHash is not { Length: 64 } || expectedRunHash.Any(c => !char.IsAsciiHexDigitLower(c)))
            throw new EvidenceIndexException("invalid-detail-request");
        try
        {
            using var snapshot = AefReadSnapshot.Capture(directory, _limits, cancellationToken);
            var folder = AefRunFolder.Open(snapshot.FullName);
            var verified = AefRunVerifier.Verify(folder, new AefVerifyOptions { Policy = policy }, out var documents);
            if (verified.Outcome != AefOutcome.Intact || verified.RunHash?.Value != expectedRunHash || documents is null)
                throw new EvidenceIndexException("invalid-sealed-evidence");
            var chain = OverlayChain.Verify(folder, documents);
            // A well-formed tail after the last sealed batch is visible as unsealed, never effective.
            if (chain.Problems.Any(p => p.Path != "overlays/events.ndjson" || p.Code != "uncovered"))
                throw new EvidenceIndexException("invalid-overlay");
            return Project(folder, documents, chain, expectedRunHash, resultId, at, policy, cancellationToken);
        }
        catch (AefStagingException error) { throw new EvidenceIndexException("snapshot-" + error.Code); }
    }

    internal static VerifiedResultDetail? Project(AefRunFolder folder, AefRunDocuments documents, OverlayChain chain,
        string expectedRunHash, string resultId, AefTime at, TrustPolicy? policy, CancellationToken cancellationToken,
        (EffectiveView View, string SnapshotDigest, string PolicyDigest)? prepared = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = documents.Results.Objects.Select(o => o.Value).SingleOrDefault(r => AefNode.String(r["resultId"]) == resultId);
        if (result is null) return null;
        var json = result.ToJsonString();
        if (Encoding.UTF8.GetByteCount(json) > 2 << 20) throw new EvidenceIndexException("page-byte-limit");
        var view = prepared?.View ?? EffectiveView.ComputeHistorical(folder, documents, chain, at, policy);
        var content = ReadContent(folder, documents, result, view, cancellationToken);
        var reasoning = ReadReasoning(folder, documents, result, view, content.Remaining, cancellationToken);
        var changed = view.Results.SingleOrDefault(r => r.ResultId == resultId);
        var reviews = view.Reviews.Where(r => r.Target == "run" || r.Target == resultId).ToImmutableArray();
        var events = reviews.Select(r => r.Event).Append(changed?.Event).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var assurance = view.Assurance.Where(a => events.Contains(a.Event)).ToImmutableArray();
        var shown = view.Assurance.ToDictionary(a => a.Event, a => a.Shown, StringComparer.Ordinal);
        var decisions = ImmutableArray.CreateBuilder<VerifiedDecisionEvent>();
        foreach (var line in chain.VerifiedEvents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var declaration = line.Event!;
            var kind = AefNode.String(declaration["kind"]);
            if (kind is not ("override" or "adjudicate" or "approve" or "reject")) continue;
            var target = AefNode.String(declaration["target"]?["result"]);
            if (target != resultId && !(target is null && (kind is "approve" or "reject"))) continue;
            var id = AefNode.String(declaration["eventId"])!;
            decisions.Add(new(line.Number, id, kind, target ?? "run", AefNode.String(declaration["at"])!,
                AefNode.String(declaration["by"]?["identity"])!, shown[id], AefNode.String(declaration["state"]),
                AefNode.String(declaration["reason"]), events.Contains(id)));
        }
        var state = AefNode.String(result["state"])!;
        var digest = prepared?.SnapshotDigest ?? AefRunFinalizer.SnapshotDigest(folder, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var detail = new VerifiedResultDetail(expectedRunHash, digest,
            prepared?.PolicyDigest ?? RequirementEvidenceReader.PolicyDigest(policy), at.ToString(), resultId,
            json, state, changed?.EffectiveState ?? state, changed?.Event, reviews, assurance, view.UnsealedEvents)
            { Decisions = decisions.ToImmutable(), Content = content.Items, OmittedContentItems = content.Omitted, Reasoning = reasoning,
                ToolSequence = ToolSequenceProjection.Read(result, content.Items, cancellationToken) };
        if (System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(detail).Length > 2 << 20)
            throw new EvidenceIndexException("page-byte-limit");
        return detail;
    }

    private static (ImmutableArray<VerifiedEvidenceContent> Items, int Omitted, int Remaining) ReadContent(
        AefRunFolder folder, AefRunDocuments documents, JsonObject result, EffectiveView view, CancellationToken cancellationToken)
    {
        if (result["evidence"] is not JsonArray references) return ([], 0, 256 * 1024);
        var declarations = documents.Evidence.Objects.Select(line => line.Value)
            .ToDictionary(item => AefNode.String(item["evidenceId"])!, StringComparer.Ordinal);
        var items = ImmutableArray.CreateBuilder<VerifiedEvidenceContent>();
        var remaining = 256 * 1024;
        foreach (var reference in references.Take(32))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = AefNode.String(reference)!;
            if (!declarations.TryGetValue(id, out var declaration))
                throw new EvidenceIndexException("invalid-sealed-evidence");
            var kind = AefNode.String(declaration["kind"])!;
            var digest = AefNode.String(declaration["digest"]);
            var blob = AefNode.String(declaration["link"]?["blob"]);
            var blobHash = blob is { Length: 71 } && blob.StartsWith("sha256:", StringComparison.Ordinal) ? blob[7..] : null;
            var status = "not-text";
            string? text = null;
            long? length = null;
            // Privacy applies even when a redacted file is still present and even for an earlier view time.
            if (blobHash is not null && view.Withheld.Contains(blobHash, StringComparer.Ordinal)) status = "withheld";
            else if (kind is "input" or "output" or "expected" or "judge_reasoning" or "document" or "transcript" or "tool_call")
            {
                if (blob is null) status = "external"; // Never fetch a URI or treat a span reference as local text.
                else
                {
                    if (blobHash is null) throw new EvidenceIndexException("invalid-sealed-evidence");
                    (status, text, length) = ReadLocalText(folder, blobHash, view, ref remaining, cancellationToken);
                }
            }
            items.Add(new(id, kind, status, text, digest, length));
        }
        return (items.ToImmutable(), references.Count - items.Count, remaining);
    }

    private static VerifiedJudgeReasoning? ReadReasoning(AefRunFolder folder, AefRunDocuments documents,
        JsonObject result, EffectiveView view, int remaining, CancellationToken cancellationToken)
    {
        if (result["reasoning"] is not JsonObject declaration) return null;
        var digest = AefNode.String(declaration["blob"])!;
        var declaredBytes = checked((long)AefNode.Number(declaration["bytes"])!.Value);
        var hash = digest[7..];
        if (view.Withheld.Contains(hash, StringComparer.Ordinal)) return new(digest, declaredBytes, "withheld", null);
        if (AefNode.String(documents.Run?["contentCapture"]) != "on") return new(digest, declaredBytes, "capture-off", null);
        var content = ReadLocalText(folder, hash, view, ref remaining, cancellationToken);
        return new(digest, declaredBytes, content.Status, content.Text);
    }

    private static (string Status, string? Text, long? Bytes) ReadLocalText(AefRunFolder folder,
        string hash, EffectiveView view, ref int remaining, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (view.Withheld.Contains(hash, StringComparer.Ordinal)) return ("withheld", null, null);
        var path = AefRunFolder.BlobPath(hash);
        if (!AefRunFolder.IsBlobPath(path, out _)) throw new EvidenceIndexException("invalid-sealed-evidence");
        var length = folder.Size(path);
        if (length > 64 * 1024 || length > remaining) return ("too-large", null, length);
        var bytes = folder.Read(path, 64 * 1024); remaining -= bytes.Length;
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            if (!text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))) return ("available", text, length);
        }
        catch (DecoderFallbackException) { }
        return ("not-text", null, length);
    }
}

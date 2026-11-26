// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.CommandLine;
using System.Security.Cryptography;
using System.Text.Json;
using AgentEval.Indexing;
using AgentEval.MissionControl.Core;
using AgentEval.Results;
using AgentEval.Results.Json;
using AgentEval.Results.Signatures;
using AgentEval.Results.Writing;

namespace AgentEval.Cli.Commands;

/// <summary>Previews or records an explicit human decision through the shared local journal transaction.</summary>
internal static partial class DecideCommand
{
    internal static Command Create()
    {
        var directory = new Argument<string?>("run-dir") { Arity = ArgumentArity.ZeroOrOne, Description = "An explicitly selected sealed AEF folder; omit only in exact configured --index/--source-id mode." };
        var kind = new Option<string>("--kind") { Required = true, Description = "approve, reject, waive, override, adjudicate, acknowledge or accept_baseline." };
        var identity = new Option<string>("--by") { Required = true, Description = "Stable opaque local identity. Self-attested unless the batch signature verifies under --policy; never team authentication." };
        var reason = new Option<string>("--reason") { Required = true, Description = "Explicit reason, at most 4096 characters." };
        var json = new Option<bool>("--json") { Description = "Print the proposed action or recorded event identifiers as JSON." };
        var result = new Option<string?>("--result") { Description = "Exact result ID instead of the whole run." };
        var requirement = new Option<string?>("--requirement") { Description = "Exact requirement for waive, acknowledge or accept_baseline; instead of --result." };
        var expires = new Option<string?>("--expires") { Description = "Required for waive: future RFC 3339 UTC time ending in Z." };
        var state = new Option<string?>("--state") { Description = "Required for override/adjudicate: non-pending effective AEF state." };
        var key = new Option<string?>("--key") { Description = "PKCS#8 PEM ECDSA P-256 signing key. Key material is never stored in evidence or reports." };
        var policy = new Option<string?>("--policy") { Description = "Caller-owned trust policy for signature identity and scoped requirement-waiver authority." };
        var preview = new Option<bool>("--preview") { Description = "Verify and display the proposed action without changing evidence or the overlay journal." };
        var expectedRun = new Option<string?>("--expect-run-hash") { Description = "Require the exact base seal hash from the reviewed preview." };
        var expectedSnapshot = new Option<string?>("--expect-snapshot") { Description = "Require the exact source snapshot including overlays; changed evidence refuses the command." };
        var expectedPolicy = new Option<string?>("--expect-policy") { Description = "Require the exact normalized trust-policy digest." };
        var command = new Command("decide", "Preview or explicitly append and seal a local human decision on an AEF run.");
        var indexed = AddIndexedOptions(command);
        command.Add(directory);
        foreach (var option in new Option[] { kind, identity, reason, json, result, requirement, expires, state, key, policy, preview, expectedRun, expectedSnapshot, expectedPolicy }) command.Add(option);
        command.SetAction((ParseResult parsed, CancellationToken token) => Task.FromResult(Run(
            parsed.GetValue(directory)!, parsed.GetValue(kind)!, parsed.GetValue(identity)!, parsed.GetValue(reason)!,
            parsed.GetValue(json), Console.Out, Console.Error, result: parsed.GetValue(result), requirement: parsed.GetValue(requirement),
            expires: parsed.GetValue(expires), state: parsed.GetValue(state), keyPath: parsed.GetValue(key), policyPath: parsed.GetValue(policy),
            preview: parsed.GetValue(preview), expectedRunHash: parsed.GetValue(expectedRun), expectedSnapshotDigest: parsed.GetValue(expectedSnapshot),
            expectedPolicyDigest: parsed.GetValue(expectedPolicy), cancellationToken: token, indexed: indexed(parsed))));
        return command;
    }

    internal static int Run(string? directory, string kind, string identity, string reason, bool json,
        TextWriter stdout, TextWriter stderr, TimeProvider? clock = null, string? result = null,
        string? requirement = null, string? expires = null, string? state = null, string? keyPath = null,
        bool preview = false, string? expectedRunHash = null, string? expectedSnapshotDigest = null,
        string? policyPath = null, string? expectedPolicyDigest = null, CancellationToken cancellationToken = default,
        IndexedSelection? indexed = null)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!AefNames.TryParse<AefOverlayKind>(kind, out var decision) || decision is AefOverlayKind.Annotate or AefOverlayKind.Redact)
                throw new ArgumentException("Expected one of the seven local decision kinds.");
            AefState? effectiveState = null;
            if (state is not null && !AefNames.TryParse(state, out effectiveState)) throw new ArgumentException("Expected an exact AEF state name.");
            if (indexed is not null && directory is not null) throw new ArgumentException("Select a run directory or an indexed source, never both.");
            if (indexed is null)
            {
                if (!Directory.Exists(directory)) throw new DirectoryNotFoundException();
                directory = Path.GetFullPath(directory!);
            }
            using var signer = keyPath is null ? null : AefSigningKey.Load(keyPath);
            var policy = policyPath is null ? null : indexed is null ? TrustPolicy.Load(policyPath)
                : TrustPolicy.Parse(RequirementCatalogueFile.ReadBytes(Absolute(policyPath)));
            IAefDecisionJournal journal = new AefDecisionJournal(policy, signer, clock);
            var intent = new AefDecisionIntent
            {
                Kind = decision.Value, Target = new() { Result = result, Requirement = requirement }, Identity = identity, Reason = reason,
                State = effectiveState, Expires = expires is null ? null : AefTime.Parse(expires)
            };
            var configured = indexed is null ? null : PreviewIndexed(indexed, intent, journal, policy,
                expectedRunHash, expectedSnapshotDigest, expectedPolicyDigest, cancellationToken);
            var proposed = configured?.Ticket.Preview ?? journal.Preview(directory!, intent,
                new(expectedRunHash, expectedSnapshotDigest, expectedPolicyDigest), cancellationToken: cancellationToken);
            if (preview)
            {
                if (json) WriteReport(stdout, new { preview = true, runId = proposed.RunId, runHash = proposed.RunHash,
                    snapshotDigest = proposed.SnapshotDigest, policyDigest = proposed.PolicyDigest, kind, resultId = result, requirementId = requirement,
                    reason, identity, state, expires = intent.Expires?.ToString(), assurance = proposed.ClaimedAssurance,
                    signingKeyTrusted = proposed.SigningKeyTrusted, expectedVerifiedAssurance = proposed.ExpectedVerifiedAssurance,
                    expectedRequirementWaiverAuthorized = proposed.ExpectedRequirementWaiverAuthorized,
                    previewedAt = proposed.PreviewedAt, validUntil = proposed.ValidUntil, nextBatch = proposed.NextBatch }, configured);
                else stdout.WriteLine($"Preview {kind} for {result ?? requirement ?? "the run"}; expected reader assurance {proposed.ExpectedVerifiedAssurance}. Snapshot {proposed.SnapshotDigest}. No evidence or journal changes.");
                return ExitCodes.Success;
            }
            var selectedReceipt = configured is null ? null : Require(configured.Service.Record(configured.Ticket, cancellationToken));
            var recorded = selectedReceipt?.Receipt ?? journal.Record(directory!, proposed, cancellationToken: cancellationToken);
            if (json) WriteReport(stdout, new { eventId = recorded.EventId, runId = recorded.RunId, resultId = result,
                requirementId = requirement, expires = intent.Expires?.ToString(), state, kind, assurance = recorded.ClaimedAssurance,
                identityVerified = recorded.VerifiedAssurance == "signed", verifiedAssurance = recorded.VerifiedAssurance,
                requirementWaiverAuthorized = recorded.RequirementWaiverAuthorized, batch = recorded.Batch, sealPath = recorded.SealPath,
                runHash = recorded.RunHash, snapshotBefore = recorded.SnapshotBefore, snapshotAfter = recorded.SnapshotAfter, at = recorded.At }, configured, selectedReceipt?.SourceStillCurrent);
            else stdout.WriteLine($"Recorded {kind} for {result ?? requirement ?? "the run"} as {recorded.EventId}, batch {recorded.Batch} ({recorded.VerifiedAssurance}; local identity). Sealed results and producer gates are unchanged.");
            return ExitCodes.Success;
        }
        catch (IndexedRefusal error)
        {
            stderr.WriteLine(error.Code == "decision-write-incomplete"
                ? "Decision write may be incomplete. Inspect the selected source and journal before retrying; forensic bytes are retained."
                : $"Decision refused ({error.Code}). Reverify the exact configured source, subject, snapshot and authority before a new preview.");
            return error.State is QueryState.InvalidRequest or QueryState.NotConfigured ? ExitCodes.UsageError : ExitCodes.TestFailure;
        }
        catch (AefDecisionException error)
        {
            stderr.WriteLine(error.WriteMayHaveOccurred
                ? "Decision write may be incomplete. Inspect and verify the exact run and overlay journal before retrying; forensic bytes are retained."
                : $"Decision refused ({error.Code}). Inspect the exact target and journal before creating a new preview.");
            return !error.WriteMayHaveOccurred && (error.Code is "invalid-input" or "target-not-found" or "preview-mismatch" or "input-or-storage-unavailable")
                ? ExitCodes.UsageError : ExitCodes.TestFailure;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or FormatException or NotSupportedException or CryptographicException or AefReadException or EvidenceIndexException)
        {
            stderr.WriteLine("Decision input or storage error. Expected valid bounded arguments, readable signing/trust configuration and an intact sealed run. No automatic retry or journal repair.");
            return ExitCodes.UsageError;
        }
    }
}

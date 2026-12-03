// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Results.Ingestion;
using AgentEval.Results.Integrity;
using AgentEval.Results.Json;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;

namespace AgentEval.Results.Adapters.Reading;

/// <summary>Whether the bound run's attestation establishes a signer under the supplied policy.</summary>
public enum AefAttestationStatus
{
    /// <summary>No attestation file is present.</summary>
    Unsigned,
    /// <summary>An attestation exists and no trust policy was supplied.</summary>
    PolicyNotConfigured,
    /// <summary>The supplied policy did not verify a signer.</summary>
    SignerNotVerified,
    /// <summary>The supplied policy verified at least one signer.</summary>
    SignerVerified,
    /// <summary>Run integrity or identity prevented a signer determination.</summary>
    NotEvaluated,
}

/// <summary>One verified seal subject. Authorized withholding replaces the byte comparison for this file.</summary>
public sealed record AefIntegrityFile(string Path, bool Withheld);

/// <summary>Detached integrity facts for the requested seal. Invalid evidence returns diagnostics only.</summary>
public sealed record AefRunIntegrity(bool Intact, AefAttestationStatus Attestation, IReadOnlyList<string> VerifiedSigners,
    IReadOnlyList<AefIntegrityFile> Files, IReadOnlyList<AefProblem> Problems);

/// <summary>Reads custody facts from the same bounded copy used to verify the run.</summary>
public sealed class AefRunIntegrityReader
{
    /// <summary>Inspects only the requested seal and never returns run content or a replacement run's inventory.</summary>
    public AefRunIntegrity Read(string directory, string runHash, TrustPolicy? policy = null, CancellationToken cancellationToken = default)
    {
        using var snapshot = Capture(directory, cancellationToken);
        var folder = AefRunFolder.Open(snapshot.FullName);
        var seal = AefSealDocument.Read(folder);
        cancellationToken.ThrowIfCancellationRequested();
        if (seal.RunHash is null || !string.Equals(seal.RunHash, runHash, StringComparison.Ordinal))
            return new(false, AefAttestationStatus.NotEvaluated, [], [], [new(SealVerifier.SealPath, "selection-hash-mismatch")]);

        var verification = AefRunVerifier.Verify(folder, new() { Policy = policy });
        cancellationToken.ThrowIfCancellationRequested();
        if (verification.Outcome != AefOutcome.Intact)
            return new(false, AefAttestationStatus.NotEvaluated, [], [], verification.Problems);

        var signers = verification.SignedBy ?? [];
        var attestation = !folder.Has(SealVerifier.AttestationPath) ? AefAttestationStatus.Unsigned
            : policy is null ? AefAttestationStatus.PolicyNotConfigured
            : signers.Count > 0 ? AefAttestationStatus.SignerVerified : AefAttestationStatus.SignerNotVerified;
        var withheld = verification.Problems.Where(problem => problem.Code == "withheld")
            .Select(problem => problem.Path).ToHashSet(StringComparer.Ordinal);
        var files = seal.SubjectNames.Order(StringComparer.Ordinal).Select(path => new AefIntegrityFile(path, withheld.Contains(path))).ToArray();
        return new(true, attestation, signers, files, []);
    }

    private static AefOwnedSnapshot Capture(string directory, CancellationToken cancellationToken)
    {
        const long maxBytes = 1L << 30;
        try
        {
            return AefOwnedSnapshot.Capture(directory, new AefStagingOptions
            {
                MaxFiles = 100_000, MaxBytes = maxBytes, MaxFileBytes = maxBytes,
            }, cancellationToken);
        }
        catch (AefSnapshotException error) when (error.Code is "snapshot-limit" or "size-limit")
        { throw new AefLimitException(error.Message); }
        catch (AefStagingException error) when (error.Code == "limit")
        { throw new AefLimitException(error.Message); }
    }
}

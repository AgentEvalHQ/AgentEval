// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Results.Ingestion;
using AgentEval.Results.Suites;

namespace AgentEval.Results.Adapters.Comparison;

/// <summary>Verified identity and comparison facts read from the same owned bounded source copy.</summary>
public sealed record CapturedAefComparison(SuiteIdentity Identity, AefComparisonRun Run, long CapturedBytes);

/// <summary>Captures ordinary files before invoking the existing identity and comparison readers.</summary>
public interface IBoundedAefComparisonReader
{
    /// <summary>Requires the selected seal hash; maximumBytes is an aggregate caller-owned budget within 1..64 MiB.</summary>
    CapturedAefComparison Read(string directory, string runHash, long maximumBytes, CancellationToken cancellationToken = default);
}

/// <summary>Path-free capture refusal with a stable code, separate from comparison eligibility.</summary>
public sealed class AefComparisonCaptureException : IOException
{
    internal AefComparisonCaptureException(string code) : base("Expected: bounded ordinary comparison evidence. Actual: capture refused. " +
        "Suggestions: verify the selected run and capture budget. Because: comparison must use owned verified bytes.") => Code = code;
    /// <summary>capture-limit or evidence-unavailable; contains no physical location or raw exception text.</summary>
    public string Code { get; }
}

/// <summary>Reuses AEF snapshot/verification and comparison semantics without introducing a second parser.</summary>
public sealed class BoundedAefComparisonReader(IAefComparisonReader comparisons, ISuiteIdentityReader identities) : IBoundedAefComparisonReader
{
    private readonly IAefComparisonReader _comparisons = comparisons ?? throw new ArgumentNullException(nameof(comparisons));
    private readonly ISuiteIdentityReader _identities = identities ?? throw new ArgumentNullException(nameof(identities));
    /// <inheritdoc />
    public CapturedAefComparison Read(string directory, string runHash, long maximumBytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumBytes is < 1 or > (64L << 20)) throw new ArgumentOutOfRangeException(nameof(maximumBytes),
            "Expected: 1..64 MiB. Actual: invalid comparison capture budget. Suggestions: use the shared limits. Because: callers cannot remove capture bounds.");
        try
        {
            using var snapshot = AefOwnedSnapshot.Capture(directory, new AefStagingOptions
            { MaxBytes = maximumBytes, MaxFileBytes = maximumBytes }, cancellationToken);
            var identity = _identities.Read(snapshot.FullName, runHash);
            var comparison = _comparisons.Read(snapshot.FullName);
            cancellationToken.ThrowIfCancellationRequested();
            if (comparison.Integrity != "intact" || comparison.RunHash != identity.RunHash || comparison.RunHash != runHash)
                throw new InvalidDataException("Expected: comparison facts bound to the selected intact seal. Actual: identity mismatch. " +
                    "Suggestions: refresh the explicit selection. Because: another run's observations cannot satisfy it.");
            return new(identity, comparison, snapshot.Bytes);
        }
        catch (AefSnapshotException error)
        { throw new AefComparisonCaptureException(error.Code is "snapshot-limit" or "size-limit" ? "capture-limit" : "evidence-unavailable"); }
        catch (AefStagingException error)
        { throw new AefComparisonCaptureException(error.Code == "limit" ? "capture-limit" : "evidence-unavailable"); }
    }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text;
using AgentEval.Results.Ingestion;
using AgentEval.Results.Integrity;
using AgentEval.Results.Json;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;

namespace AgentEval.Results.Adapters.Reading;

/// <summary>What a verified file selection can show.</summary>
public enum AefRunFileState
{
    /// <summary>The file is in the selected seal. Preview has not tried decoding it.</summary>
    Included,
    /// <summary>The complete file is bounded UTF-8 text.</summary>
    Text,
    /// <summary>An authorized redaction suppresses the contents.</summary>
    Withheld,
    /// <summary>The run did not opt in to captured content.</summary>
    CaptureOff,
    /// <summary>The file exceeds the preview limit.</summary>
    TooLarge,
    /// <summary>The file is not safe UTF-8 text.</summary>
    NotText,
}

/// <summary>One exact relative seal subject. Withheld entries expose no file bytes or size.</summary>
public sealed record AefRunFile(string Path, AefRunFileState State, long? Size);

/// <summary>Sorted seal subjects in one bounded page.</summary>
public sealed record AefRunFilePage(int Offset, int Total, IReadOnlyList<AefRunFile> Files);

/// <summary>One complete plain-text preview, or a typed reason why the content is absent.</summary>
public sealed record AefRunFilePreview(AefRunFile File, string? Sha256, string? Text);

/// <summary>The verified run still has its seal, but its complete snapshot changed.</summary>
public sealed class AefRunFilesChangedException() : IOException("The verified run snapshot changed. Reverify the same evidence before opening a file.");

/// <summary>Reads only explicitly selected subjects from the bounded copy used for verification.</summary>
public sealed class AefRunFilesReader
{
    /// <summary>Number of entries returned in an inventory page.</summary>
    public const int PageSize = 50;

    /// <summary>Maximum preview bytes. Larger files return inventory facts only.</summary>
    public const int MaxPreviewBytes = 64 * 1024;

    /// <summary>Verifies the exact seal and returns the digest of its current owned snapshot.</summary>
    public string BindSnapshot(string directory, string runHash, TrustPolicy? policy = null,
        CancellationToken cancellationToken = default) =>
        ReadVerified(directory, runHash, null, policy, (_, _, _, _, digest) => digest, cancellationToken);

    /// <summary>Lists the exact verified seal, in ordinal path order.</summary>
    public AefRunFilePage ReadPage(string directory, string runHash, string snapshotDigest, int offset,
        TrustPolicy? policy = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return ReadSelected(directory, runHash, snapshotDigest, policy, (folder, seal, documents, withheld) =>
        {
            var names = seal.SubjectNames;
            var capture = Captured(documents);
            var page = names.Order(StringComparer.Ordinal).Skip(offset).Take(PageSize)
                .Select(path => Describe(folder, path, withheld, capture)).ToArray();
            return new AefRunFilePage(offset, names.Count, page);
        }, cancellationToken);
    }

    /// <summary>Previews a seal subject by exact ordinal path. An absent subject returns null.</summary>
    public AefRunFilePreview? Preview(string directory, string runHash, string snapshotDigest, string path,
        TrustPolicy? policy = null, CancellationToken cancellationToken = default) =>
        ReadSelected<AefRunFilePreview?>(directory, runHash, snapshotDigest, policy, (folder, seal, documents, withheld) =>
        {
            if (!seal.SubjectNames.Contains(path, StringComparer.Ordinal)) return null;
            cancellationToken.ThrowIfCancellationRequested();
            var file = Describe(folder, path, withheld, Captured(documents));
            if (file.State != AefRunFileState.Included) return new(file, null, null);

            var bytes = folder.Read(path, MaxPreviewBytes);
            var text = Decode(bytes);
            var state = text is null ? AefRunFileState.NotText : AefRunFileState.Text;
            return new(file with { State = state }, folder.Sha256(path), text);
        }, cancellationToken);

    internal static T ReadSelected<T>(string directory, string runHash, string snapshotDigest, TrustPolicy? policy,
        Func<AefRunFolder, AefSealDocument, AefRunDocuments, HashSet<string>, T> read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshotDigest);
        return ReadVerified(directory, runHash, snapshotDigest, policy, (folder, seal, documents, withheld, _) =>
            read(folder, seal, documents, withheld), cancellationToken);
    }

    private static T ReadVerified<T>(string directory, string runHash, string? expectedSnapshot, TrustPolicy? policy,
        Func<AefRunFolder, AefSealDocument, AefRunDocuments, HashSet<string>, string, T> read, CancellationToken cancellationToken)
    {
        const long maxCaptureBytes = 64L << 20;
        try
        {
            using var snapshot = AefOwnedSnapshot.Capture(directory, new AefStagingOptions
            { MaxFiles = 100_000, MaxBytes = maxCaptureBytes, MaxFileBytes = maxCaptureBytes }, cancellationToken);
            var folder = AefRunFolder.Open(snapshot.FullName);
            var seal = AefSealDocument.Read(folder);
            var verification = AefRunVerifier.Verify(folder, new() { Policy = policy });
            if (verification.Outcome != AefOutcome.Intact || seal.RunHash != runHash || verification.RunHash?.Value != runHash)
                throw new InvalidDataException("The selected sealed run failed verification.");
            var digest = AefRunFinalizer.SnapshotDigest(folder, cancellationToken);
            if (expectedSnapshot is not null && digest != expectedSnapshot)
                throw new AefRunFilesChangedException();

            var documents = AefRunDocuments.Read(folder);
            var chain = OverlayChain.Verify(folder, documents);
            if (chain.Problems.Any(problem => problem.Path != "overlays/events.ndjson" || problem.Code != "uncovered"))
                throw new InvalidDataException("The selected run's overlay chain failed verification.");
            var withheld = EffectiveView.AuthorizedRedactions(folder, chain, policy).ToHashSet(StringComparer.Ordinal);
            var result = read(folder, seal, documents, withheld, digest);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (AefSnapshotException error) when (error.Code is "snapshot-limit" or "size-limit")
        { throw new AefLimitException(error.Message); }
        catch (AefStagingException error) when (error.Code == "limit")
        { throw new AefLimitException(error.Message); }
    }

    private static bool Captured(AefRunDocuments documents) => AefNode.String(documents.Run?["contentCapture"]) == "on";

    private static AefRunFile Describe(AefRunFolder folder, string path, HashSet<string> withheld, bool capture)
    {
        if (AefRunFolder.IsBlobPath(path, out var blob))
        {
            if (withheld.Contains(blob)) return new(path, AefRunFileState.Withheld, null);
            if (!capture) return new(path, AefRunFileState.CaptureOff, null);
        }
        var size = folder.Size(path);
        return new(path, size > MaxPreviewBytes ? AefRunFileState.TooLarge : AefRunFileState.Included, size);
    }

    private static string? Decode(byte[] bytes)
    {
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            return text.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')) ? null : text;
        }
        catch (DecoderFallbackException) { return null; }
    }
}

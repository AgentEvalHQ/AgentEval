// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Buffers;
using System.Security.Cryptography;
using AgentEval.Results.Runs;

namespace AgentEval.Indexing;

// Exact byte fingerprints of the already verified, owned snapshot. This is a session guard;
// the seal and published AEF snapshot digest still use the original whole-file hashes.
internal sealed class AefTraceSourceStamp
{
    private const int ChunkSize = 1 << 20;
    private const int MaxConcurrentChunks = 4;
    private readonly FileStamp[] _files;

    private sealed record FileStamp(string Path, long Size, string? Digest, byte[][]? Chunks);

    internal AefTraceSourceStamp(AefRunFolder snapshot, CancellationToken token)
    {
        _files = new FileStamp[snapshot.Files.Count];
        for (var index = 0; index < _files.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var path = snapshot.Files[index];
            var size = snapshot.Size(path);
            _files[index] = size <= ChunkSize
                ? new(path, size, snapshot.Sha256(path), null)
                : new(path, size, null, HashChunks(snapshot, path, size, token));
        }
    }

    internal bool Matches(AefRunFolder folder, CancellationToken token)
    {
        if (folder.PathProblems.Count != 0 || folder.OverlayIrregular.Count != 0 || folder.OverlaysOverLimit ||
            folder.Files.Count != _files.Length)
            return false;

        // Validate the complete inventory and size budget before hashing any changed input.
        for (var index = 0; index < _files.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var file = _files[index];
            if (folder.Files[index] != file.Path || folder.Size(file.Path) != file.Size) return false;
        }
        foreach (var file in _files)
        {
            token.ThrowIfCancellationRequested();
            if (file.Chunks is null)
            {
                if (folder.Sha256(file.Path) != file.Digest) return false;
                continue;
            }
            var actual = HashChunks(folder, file.Path, file.Size, token);
            for (var index = 0; index < actual.Length; index++)
                if (!CryptographicOperations.FixedTimeEquals(actual[index], file.Chunks[index])) return false;
        }
        return true;
    }

    private static byte[][] HashChunks(AefRunFolder folder, string path, long size, CancellationToken token)
    {
        using var input = folder.OpenRandomRead(path);
        var handle = input.SafeFileHandle;
        if (RandomAccess.GetLength(handle) != size) throw new IOException("The evidence file size changed.");
        var chunks = new byte[checked((int)((size + ChunkSize - 1) / ChunkSize))][];
        try
        {
            Parallel.For(0, chunks.Length, new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentChunks, CancellationToken = token }, HashChunk);
        }
        catch (AggregateException error) when (error.InnerExceptions.All(inner => inner is IOException or UnauthorizedAccessException))
        {
            throw new IOException("The evidence file could not be read.", error);
        }
        if (RandomAccess.GetLength(handle) != size || chunks.Any(chunk => chunk is null))
            throw new IOException("The evidence file changed during the read.");
        return chunks;

        void HashChunk(int index)
        {
            var start = (long)index * ChunkSize;
            var length = (int)Math.Min(size - start, ChunkSize);
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                var filled = 0;
                while (filled < length)
                {
                    token.ThrowIfCancellationRequested();
                    var read = RandomAccess.Read(handle, buffer.AsSpan(filled, length - filled), start + filled);
                    if (read == 0) return;
                    filled += read;
                }
                chunks[index] = SHA256.HashData(buffer.AsSpan(0, length));
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
    }
}

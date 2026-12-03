// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Results.Json;

namespace AgentEval.Indexing;

/// <summary>A known durable publication. Cancellation after the atomic move does not erase this receipt.</summary>
public sealed record CheckpointPlanningReceipt(string CheckpointId, string Fingerprint, string WorkspaceId);

/// <summary>Explicit workspace-owned immutable drafts, separate from source evidence and decided checkpoint files.</summary>
public interface ICheckpointPlanningStore
{
    /// <summary>Creates a new checkpoint bundle only. Rechecks authority while holding the store lock and immediately before publication.</summary>
    CheckpointPlanningReceipt Save(CheckpointPlanningBundle bundle, Action<CancellationToken> checkAuthority,
        CancellationToken cancellationToken = default);
    /// <summary>Reopens exact persisted bytes, refusing changed hashes, nonordinary files and an incorrect workspace owner.</summary>
    CheckpointPlanningBundle Open(string checkpointId, CancellationToken cancellationToken = default);
}

/// <summary>Bounded local draft store. No source discovery, overwriting, migrations or implicit write authority.</summary>
public sealed class CheckpointPlanningStore : ICheckpointPlanningStore
{
    private const string Marker = "planning-store.json";
    private readonly string _root;
    private readonly string _workspaceId;
    private static readonly HashSet<string> Names = new(new[] { "template.json", "checkpoint.json", "run-plan.json", "preview.json" }
        .Concat(Enumerable.Range(2, 7).Select(i => "run-plan-" + i + ".json")), StringComparer.Ordinal);

    /// <summary>Configures an absolute, dedicated root and workspace identity without creating any files. The host must grant ownership explicitly.</summary>
    public CheckpointPlanningStore(string root, string workspaceId, IReadOnlyList<string>? protectedEvidenceRoots = null)
    {
        if (!Path.IsPathFullyQualified(root) || string.IsNullOrWhiteSpace(workspaceId) || workspaceId.Length > 256 || workspaceId.Any(char.IsControl))
            throw Bad("invalid store path or workspace identity");
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)); _workspaceId = workspaceId;
        if (protectedEvidenceRoots is not null)
        {
            if (protectedEvidenceRoots.Count > 256 || protectedEvidenceRoots.Any(p => !Path.IsPathFullyQualified(p))) throw Bad("invalid protected root configuration");
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var evidence in protectedEvidenceRoots.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))))
                if (string.Equals(evidence, _root, comparison) || _root.StartsWith(evidence + Path.DirectorySeparatorChar, comparison) ||
                    evidence.StartsWith(_root + Path.DirectorySeparatorChar, comparison)) throw Bad("planning root overlaps configured evidence authority");
        }
        OrdinaryAncestors(_root);
    }

    /// <inheritdoc />
    public CheckpointPlanningReceipt Save(CheckpointPlanningBundle bundle, Action<CancellationToken> checkAuthority,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bundle); ArgumentNullException.ThrowIfNull(checkAuthority);
        cancellationToken.ThrowIfCancellationRequested(); OrdinaryAncestors(_root); checkAuthority(cancellationToken);
        Directory.CreateDirectory(_root); OrdinaryAncestors(_root); OwnRoot(create: true);
        var lockPath = Path.Combine(_root, ".writer.lock");
        if (Path.Exists(lockPath)) OrdinaryFile(lockPath);
        using var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        OwnRoot(create: false); checkAuthority(cancellationToken);
        var destination = Path.Combine(_root, Key(bundle.CheckpointId));
        if (Path.Exists(destination)) throw Bad("checkpoint identity already exists; saved/decided bytes are immutable");
        var staging = Path.Combine(_root, ".draft-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var published = false;
        try
        {
            var files = bundle.Files(); var hashes = new JsonObject();
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Names.Contains(file.Key) || file.Value.Length > 1 << 20) throw Bad("invalid draft file or size");
                Write(Path.Combine(staging, file.Key), file.Value); hashes[file.Key] = CheckpointPlanningBundle.Hash(file.Value);
            }
            Write(Path.Combine(staging, "bundle.json"), AefJsonWriter.Document(new JsonObject
            {
                ["schemaVersion"] = "1.0", ["workspaceId"] = _workspaceId, ["checkpointId"] = bundle.CheckpointId,
                ["fingerprint"] = bundle.Fingerprint, ["files"] = hashes
            }, 1 << 20));
            cancellationToken.ThrowIfCancellationRequested(); checkAuthority(cancellationToken); OwnRoot(create: false);
            OrdinaryAncestors(staging);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(staging, destination); published = true;
            // Commit point above. Do not throw from token/authority callbacks after a known successful move.
            return new(bundle.CheckpointId, bundle.Fingerprint, _workspaceId);
        }
        finally
        {
            // Only our generated staging directory, with checked path and ordinary entries, is removed on precommit failure.
            if (!published && Directory.Exists(staging))
            {
                OrdinaryAncestors(staging);
                foreach (var path in Directory.EnumerateFileSystemEntries(staging))
                {
                    if (!Names.Contains(Path.GetFileName(path)) && Path.GetFileName(path) != "bundle.json") throw Bad("unexpected staging entry");
                    OrdinaryFile(path); File.Delete(path);
                }
                Directory.Delete(staging, recursive: false);
            }
        }
    }

    /// <inheritdoc />
    public CheckpointPlanningBundle Open(string checkpointId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested(); OrdinaryAncestors(_root); OwnRoot(create: false);
        var directory = Path.Combine(_root, Key(checkpointId)); OrdinaryAncestors(directory);
        var metadata = AefJsonReader.ParseDocument(Read(Path.Combine(directory, "bundle.json")));
        if ((string?)metadata["schemaVersion"] != "1.0" || (string?)metadata["workspaceId"] != _workspaceId ||
            (string?)metadata["checkpointId"] != checkpointId || metadata["files"] is not JsonObject hashes || hashes.Count is < 3 or > 11)
            throw Bad("bundle owner or identity mismatch");
        if (!hashes.ContainsKey("checkpoint.json") || !hashes.ContainsKey("template.json") || !hashes.ContainsKey("preview.json")) throw Bad("required draft files absent");
        if (!Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal)
            .SetEquals(hashes.Select(p => p.Key).Append("bundle.json"))) throw Bad("unexpected bundle entries");
        var files = new Dictionary<string, byte[]>();
        foreach (var hash in hashes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Names.Contains(hash.Key)) throw Bad("unknown draft filename");
            var bytes = Read(Path.Combine(directory, hash.Key));
            if ((string?)hash.Value != CheckpointPlanningBundle.Hash(bytes)) throw Bad("persisted draft hash changed");
            files.Add(hash.Key, bytes);
        }
        var bundle = new CheckpointPlanningBundle(files);
        if (bundle.CheckpointId != checkpointId || bundle.Fingerprint != (string?)metadata["fingerprint"]) throw Bad("bundle identity changed");
        return bundle;
    }

    private void OwnRoot(bool create)
    {
        OrdinaryAncestors(_root);
        var path = Path.Combine(_root, Marker);
        if (!File.Exists(path))
        {
            if (!create || Directory.EnumerateFileSystemEntries(_root).Any(p => Path.GetFileName(p) != ".writer.lock"))
                throw Bad("root is not an empty dedicated planning store");
            Write(path, AefJsonWriter.Document(new JsonObject { ["schemaVersion"] = "1.0", ["workspaceId"] = _workspaceId }));
        }
        var marker = AefJsonReader.ParseDocument(Read(path));
        if ((string?)marker["schemaVersion"] != "1.0" || (string?)marker["workspaceId"] != _workspaceId || marker.Count != 2)
            throw Bad("planning store belongs to another workspace");
    }
    private static string Key(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 1024 || id.Any(char.IsControl)) throw Bad("invalid checkpoint identity");
        return CheckpointPlanningBundle.Hash(Encoding.UTF8.GetBytes(id));
    }
    private static void Write(string path, byte[] bytes)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes); output.Flush(flushToDisk: true);
    }
    private static byte[] Read(string path)
    {
        OrdinaryFile(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > 1 << 20) throw Bad("draft file exceeds 1 MiB");
        var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes); return bytes;
    }
    private static void OrdinaryFile(string path)
    {
        var flags = File.GetAttributes(path);
        if ((flags & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0) throw Bad("nonordinary draft file");
    }
    private static void OrdinaryAncestors(string path)
    {
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0) throw Bad("linked planning directory");
    }
    private static IOException Bad(string actual) => new("Expected: a dedicated ordinary workspace-owned immutable planning store. Actual: " + actual +
        ". Suggestions: use the explicitly configured empty planning root and a new checkpoint identity; reopen existing drafts instead of replacing them. Because: evidence and decided bytes cannot be overwritten.");
}

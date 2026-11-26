// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AgentEval.Indexing;
using AgentEval.Results.Checkpoints;
using AgentEval.Results.Json;
using AgentEval.Results.Requirements;
using AgentEval.Results.Signatures;

namespace AgentEval.MissionControl.Core;

/// <summary>A path-free configured template choice. Exact original bytes remain available for a versioned editor.</summary>
public sealed record PlanningTemplateDescriptor(string Id, string Ref, string Version, string Digest);

/// <summary>One explicit bounded planning configuration shared by CLI and native hosts. Loading never creates a store or index.</summary>
public sealed class CheckpointPlanningConfiguration
{
    private readonly Dictionary<string, byte[]> _inputs = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<string, CheckpointTemplate> _templates = new(StringComparer.Ordinal);
    private readonly SqliteEvidenceSourceReader _index;
    private readonly (string Id, long Generation) _stamp;

    private CheckpointPlanningConfiguration(string path, IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? overrides,
        Action<CancellationToken>? additionalAuthorityGuard)
    {
        ConfigurationPath = Absolute(path); var document = AefJsonReader.ParseDocument(Input(path));
        Members(document, "schemaVersion", "workspaceId", "index", "roots", "templates", "store", "catalogue", "policy", "aliases");
        if (Text(document, "schemaVersion") != "1.0") throw Bad("unsupported planning configuration schemaVersion");
        WorkspaceId = Text(document, "workspaceId"); IndexPath = Absolute(Text(document, "index")); StorePath = Absolute(Text(document, "store"));
        if (document["roots"] is not JsonArray { Count: > 0 and <= 256 } roots) throw Bad("roots must contain 1..256 explicit AEF roots");
        var configuredRoots = roots.Select(node =>
        {
            var root = Object(node, "roots[]"); Members(root, "id", "path");
            return new EvidenceIndexRoot(Text(root, "id"), Absolute(Text(root, "path")), IndexedEvidenceKind.Aef);
        }).ToArray();
        _ = new EvidenceIndexRootPlanner().Plan(configuredRoots); Roots = Array.AsReadOnly(configuredRoots);
        if (document["templates"] is not JsonArray { Count: > 0 and <= 16 } templates) throw Bad("templates must contain 1..16 explicit versioned templates");
        foreach (var node in templates)
        {
            var item = Object(node, "templates[]"); Members(item, "id", "path"); var id = Text(item, "id");
            var original = new CheckpointTemplateReader().Read(Input(Text(item, "path")));
            var effective = overrides is not null && overrides.TryGetValue(id, out var bytes) ? new CheckpointTemplateReader().Read(bytes) : original;
            if (effective.Digest != original.Digest && effective.Ref == original.Ref && effective.Version == original.Version)
                throw Bad("an edited template requires a new ref/version; the configured version is immutable");
            if (!_templates.TryAdd(id, effective)) throw Bad("duplicate template ID");
        }
        if (overrides is not null && (overrides.Count > 16 || overrides.Keys.Any(k => !_templates.ContainsKey(k)))) throw Bad("unknown template override");
        var catalogue = Optional(document, "catalogue") is { } cataloguePath ? new RequirementCatalogueReader().Read(Input(cataloguePath)) : null;
        var policy = Optional(document, "policy") is { } policyPath ? TrustPolicy.Parse(Input(policyPath)) : null;
        var aliases = new List<PlanningSubjectAlias>();
        if (document["aliases"] is { } aliasNode)
        {
            if (aliasNode is not JsonArray { Count: <= 64 } entries) throw Bad("aliases exceeds 64");
            foreach (var node in entries)
            {
                var entry = Object(node, "aliases[]"); Members(entry, "requestedVersion", "subject");
                var subject = Object(entry["subject"], "aliases[].subject"); Members(subject, "ref", "version", "image", "deployment", "endpoint");
                aliases.Add(new(Text(subject, "ref"), Text(entry, "requestedVersion"), new()
                {
                    Ref = Text(subject, "ref"), Version = Text(subject, "version"), Image = Optional(subject, "image"),
                    Deployment = Optional(subject, "deployment"), Endpoint = Optional(subject, "endpoint")
                }));
            }
        }
        _index = new(new EvidenceIndexOptions { DatabasePath = IndexPath });
        var stamp = _index.Read(new(PageSize: 1)); _stamp = (stamp.InstanceId, stamp.Generation);
        ConfigurationDigest = Hash(_inputs[ConfigurationPath]);
        AuthorityDigest = QueryReportJson.Digest(new
        {
            configuration = ConfigurationPath, inputs = _inputs.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { path = p.Key, digest = Hash(p.Value) }).ToArray(),
            templates = _templates.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { id = p.Key, digest = p.Value.Digest }).ToArray(),
            indexInstance = _stamp.Id, indexGeneration = _stamp.Generation
        });
        Templates = Array.AsReadOnly(_templates.Select(p => new PlanningTemplateDescriptor(p.Key, p.Value.Ref, p.Value.Version, p.Value.Digest)).ToArray());
        Service = new CheckpointPlanningService(new SqliteEvidenceSourceLookup(new() { DatabasePath = IndexPath }), configuredRoots,
            _templates, new CheckpointPlanningReader(), new CheckpointPlanningStore(StorePath, WorkspaceId, configuredRoots.Select(r => r.Directory).ToArray()),
            AuthorityDigest, token => { Recheck(token); additionalAuthorityGuard?.Invoke(token); }, catalogue, policy, aliases);
        Recheck(CancellationToken.None); additionalAuthorityGuard?.Invoke(CancellationToken.None);
    }

    /// <summary>The explicitly opened configuration file, for local command construction only.</summary>
    public string ConfigurationPath { get; }
    /// <summary>SHA-256 of the original configuration bytes.</summary>
    public string ConfigurationDigest { get; }
    /// <summary>Exact workspace, references, template drafts and index revision identity.</summary>
    public string AuthorityDigest { get; }
    /// <summary>Declared dedicated store owner.</summary>
    public string WorkspaceId { get; }
    /// <summary>Explicit configured index, never initialized by this loader.</summary>
    public string IndexPath { get; }
    /// <summary>Explicit dedicated write root, never source evidence.</summary>
    public string StorePath { get; }
    /// <summary>Explicit allowed AEF roots; no discovery adds authority.</summary>
    public IReadOnlyList<EvidenceIndexRoot> Roots { get; }
    /// <summary>Bounded versioned template choices, independent of evidence success.</summary>
    public IReadOnlyList<PlanningTemplateDescriptor> Templates { get; }
    /// <summary>The shared guarded command service, scoped to this exact configuration.</summary>
    public ICheckpointPlanningService Service { get; }
    /// <summary>Detached effective template bytes, for inspection or explicit versioned editing.</summary>
    public byte[] TemplateBytes(string id) => _templates[id].ToBytes();
    /// <summary>Loads explicit absolute ordinary files. In-memory edits need a new template ref/version and are persisted only by an explicit Save.</summary>
    public static CheckpointPlanningConfiguration Load(string path,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? templateOverrides = null, Action<CancellationToken>? additionalAuthorityGuard = null) =>
        new(path, templateOverrides, additionalAuthorityGuard);

    /// <summary>Refuses changed source documents or index identity, including when no candidate evidence was selected.</summary>
    public void Recheck(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var input in _inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Hash(Read(input.Key)) != Hash(input.Value)) throw new EvidenceIndexException("planning-authority-changed");
        }
        var stamp = _index.Read(new(PageSize: 1), cancellationToken);
        if (stamp.InstanceId != _stamp.Id || stamp.Generation != _stamp.Generation) throw new EvidenceIndexException("planning-index-changed");
    }

    private byte[] Input(string path)
    {
        path = Absolute(path);
        if (_inputs.TryGetValue(path, out var existing)) return existing.ToArray();
        var bytes = Read(path); _inputs.Add(path, bytes); return bytes.ToArray();
    }
    private static byte[] Read(string path)
    {
        for (var parent = new FileInfo(path).Directory; parent is not null; parent = parent.Parent)
            if (parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0) throw Bad("linked authority directory");
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0) throw Bad("nonordinary authority file");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > 1 << 20) throw Bad("configuration or referenced document exceeds 1 MiB");
        var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes); return bytes;
    }
    private static string Absolute(string path) => Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : throw Bad("planning references must be absolute");
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static JsonObject Object(JsonNode? value, string field) => value as JsonObject ?? throw Bad(field + " must be an object");
    private static void Members(JsonObject value, params string[] names)
    { if (value.Any(p => !names.Contains(p.Key, StringComparer.Ordinal))) throw Bad("unknown member: " + string.Join(", ", value.Select(p => p.Key).Except(names, StringComparer.Ordinal))); }
    private static string Text(JsonObject value, string field)
    {
        if (value[field] is not JsonValue node || !node.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text) || text.Length > 4096 || text.Any(char.IsControl))
            throw Bad("missing or invalid " + field);
        return text;
    }
    private static string? Optional(JsonObject value, string field) => value[field] is null ? null : Text(value, field);
    private static FormatException Bad(string actual) => new("Expected: closed bounded planning configuration with absolute explicit references. Actual: " + actual +
        ". Suggestions: correct the named field and retain an immutable template version. Because: loading configuration must not create storage, infer policy or follow links.");
}

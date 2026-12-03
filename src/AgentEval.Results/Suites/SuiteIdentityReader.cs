// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AgentEval.Results.Integrity;
using AgentEval.Results.Json;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;

namespace AgentEval.Results.Suites;

/// <summary>A detached identity snapshot from an intact sealed run; only the verifying reader constructs it.</summary>
public sealed class SuiteIdentity
{
    internal SuiteIdentity(string runHash, string runId, string status, string scope, string? reference,
        string? version, string? contentDigest, SuiteDefinitionManifest? definition,
        string? subjectRef, string? subjectKind, string? subjectVersion, AefTime? endedAt, string? gitBranch)
    {
        RunHash = runHash; RunId = runId; RunStatus = status; Scope = scope;
        SuiteRef = reference; SuiteVersion = version; ContentDigest = contentDigest; Definition = definition;
        SubjectRef = subjectRef; SubjectKind = subjectKind; SubjectVersion = subjectVersion;
        EndedAt = endedAt; GitBranch = gitBranch;
    }

    /// <summary>Exact verified seal hash, without an algorithm prefix.</summary>
    public string RunHash { get; }
    /// <summary>The sealed run identifier.</summary>
    public string RunId { get; }
    /// <summary>Completed or aborted; identity compatibility does not establish result completeness.</summary>
    public string RunStatus { get; }
    /// <summary>definition, recipe, dataset, observed-roster, legacy-roster or unknown.</summary>
    public string Scope { get; }
    /// <summary>The suite reference, when declared.</summary>
    public string? SuiteRef { get; }
    /// <summary>The suite version, when declared.</summary>
    public string? SuiteVersion { get; }
    /// <summary>The header's suite digest; legacy scopes do not establish full-definition identity.</summary>
    public string? ContentDigest { get; }
    /// <summary>Exact subject reference from the same verified header snapshot; not proof of producer authority.</summary>
    public string? SubjectRef { get; }
    /// <summary>Declared subject kind, preserved verbatim rather than inferred from the suite or reference.</summary>
    public string? SubjectKind { get; }
    /// <summary>Exact declared subject version; null remains absent and never falls back to a suite version or latest.</summary>
    public string? SubjectVersion { get; }
    /// <summary>Declared end time from the verified sealed header, absent when it was not recorded.</summary>
    public AefTime? EndedAt { get; }
    /// <summary>Git branch declared by CLI provenance in the sealed header, absent when unrecorded or invalid.</summary>
    public string? GitBranch { get; }
    /// <summary>Verified immutable manifest, absent for legacy or unknown identity.</summary>
    public SuiteDefinitionManifest? Definition { get; }

    /// <summary>Content-free identity and verification provenance suitable for reports.</summary>
    public JsonObject ToJson() => new()
    {
        ["runHash"] = RunHash, ["runId"] = RunId, ["runStatus"] = RunStatus, ["scope"] = Scope,
        ["suiteRef"] = SuiteRef, ["suiteVersion"] = SuiteVersion, ["suiteDigest"] = ContentDigest,
        ["definitionDigest"] = Definition?.Digest, ["frozen"] = Definition?.Frozen,
        ["subjectRef"] = SubjectRef, ["subjectKind"] = SubjectKind, ["subjectVersion"] = SubjectVersion,
    };
}

/// <summary>Verifies sealed evidence and reads its declared suite identity.</summary>
public interface ISuiteIdentityReader
{
    /// <summary>Reads one directory, optionally requiring an exact lowercase seal hash; refuses invalid or unsealed evidence.</summary>
    SuiteIdentity Read(string directory, string? expectedRunHash = null);
}

/// <summary>Reads bounded, sealed definition bytes and validates their binding to the run header.</summary>
public sealed class SuiteIdentityReader : ISuiteIdentityReader
{
    private const string ManifestPath = "ext/" + SuiteDefinitionManifest.ExtensionFile;
    private readonly TrustPolicy? _policy;

    /// <summary>Reads evidence without an authority for withheld blobs.</summary>
    public SuiteIdentityReader() : this(null) { }

    /// <summary>Uses only the supplied policy to verify authorized withholding.</summary>
    public SuiteIdentityReader(TrustPolicy? policy) => _policy = policy;

    /// <inheritdoc />
    public SuiteIdentity Read(string directory, string? expectedRunHash = null)
    {
        try { return ReadCore(directory, expectedRunHash); }
        catch (AefReadException error) { throw Bad(error.Message); }
    }

    private SuiteIdentity ReadCore(string directory, string? expectedRunHash)
    {
        if (expectedRunHash is not null && (expectedRunHash.Length != 64 || expectedRunHash.Any(c => !char.IsAsciiHexDigitLower(c))))
            throw Bad("expected run hash is not lowercase SHA-256");
        var folder = AefRunFolder.Open(directory);
        if (folder.PathProblems.Count != 0) throw Bad("run has invalid paths or exceeds the file limit");

        // Read identity bytes BEFORE verification so the folder's cached digests bind precisely these snapshots
        // to the seal. Never follow a path supplied by untrusted extension metadata or reread after verification.
        var header = AefJsonReader.ParseDocument(folder.Read("run.json", AefLimits.MaxBytesOf("run.json")));
        var manifestBytes = ReadManifest(folder);
        var verification = AefRunVerifier.Verify(folder, new() { Policy = _policy });
        return Project(header, manifestBytes, RequireIntactHash(verification, expectedRunHash));
    }

    // The index reader already verified this owned capture. A different authority still requires its own verification.
    internal SuiteIdentity ReadVerifiedSnapshot(AefRunDocuments documents, AefRunVerification verification,
        TrustPolicy? verificationPolicy)
    {
        var hash = RequireIntactHash(verification, expectedRunHash: null);
        var folder = documents.Folder;
        if (!ReferenceEquals(_policy, verificationPolicy)) return Read(folder.Root, hash);
        try
        {
            // The seal check pinned the extension's digest on this folder before these bytes are projected.
            var manifestDigest = folder.Has(ManifestPath) ? folder.Sha256(ManifestPath) : null;
            var manifestBytes = ReadManifest(folder);
            if (manifestBytes is not null &&
                !string.Equals(Convert.ToHexString(SHA256.HashData(manifestBytes)), manifestDigest, StringComparison.OrdinalIgnoreCase))
                throw Bad("sealed definition bytes changed after verification");
            return Project(documents.Run ?? throw Bad("verified run header is missing"), manifestBytes, hash);
        }
        catch (AefReadException error) { throw Bad(error.Message); }
    }

    private static byte[]? ReadManifest(AefRunFolder folder) =>
        folder.Has(ManifestPath) ? folder.Read(ManifestPath, SuiteDefinitionReader.MaxBytes) : null;

    private static string RequireIntactHash(AefRunVerification verification, string? expectedRunHash)
    {
        if (verification.Outcome != AefOutcome.Intact || verification.RunHash is null)
            throw Bad("run is " + AefRunVerification.Name(verification.Outcome) + "; " +
                string.Join(", ", verification.Problems.Select(p => $"{p.Path}: {p.Code}")));
        var runHash = verification.RunHash.Value.Value;
        if (expectedRunHash is not null && expectedRunHash != runHash)
            throw Bad("verified run hash differs from the selected hash");
        return runHash;
    }

    private static SuiteIdentity Project(JsonObject header, byte[]? manifestBytes, string runHash)
    {
        var suite = header["suite"] as JsonObject;
        var identity = (header["ext"] as JsonObject)?["agenteval.suiteIdentity"];
        if (identity is not null && identity is not JsonObject) throw Bad("suite identity metadata is not an object");
        var scope = AefNode.String(identity?["scope"]);
        SuiteDefinitionManifest? definition = null;
        if (scope == "definition")
        {
            if (manifestBytes is null) throw Bad("declared definition file is missing");
            definition = new SuiteDefinitionReader().Read(manifestBytes);
            foreach (var field in definition.Metadata())
                if (!JsonNode.DeepEquals(identity?[field.Key], field.Value))
                    throw Bad("suite identity metadata differs at " + field.Key);
            if (suite is null || AefNode.String(suite["ref"]) != definition.SuiteRef
                || AefNode.String(suite["version"]) != definition.DefinitionVersion
                || !JsonNode.DeepEquals(suite["frozen"], JsonValue.Create(definition.Frozen))
                || !JsonNode.DeepEquals(suite["digest"], JsonValue.Create(definition.SuiteContentDigest)))
                throw Bad("suite header differs from its declared definition");
            if (definition.Frozen && AefNode.String(header["execution"]?["stimulus"]) == "generated")
                throw Bad("generated stimuli claim a frozen definition");
            scope = definition.Frozen ? "definition" : "recipe";
        }
        else
        {
            if (manifestBytes is not null) throw Bad("definition file has no matching definition metadata");
            if (scope is not ("dataset" or "observed-roster" or "legacy-roster")) scope = "unknown";
        }
        var branch = AefNode.String(AefNode.At(header, "ext", "agenteval.cli", "gitBranch"));
        if (string.IsNullOrWhiteSpace(branch) || branch.Length > 256 || branch != branch.Trim() || branch.Any(char.IsControl))
            branch = null;
        return new(runHash, AefNode.String(header["runId"])!, AefNode.String(header["status"])!,
            scope, AefNode.String(suite?["ref"]), AefNode.String(suite?["version"]), AefNode.String(suite?["digest"]), definition,
            AefNode.String(header["subject"]?["ref"]), AefNode.String(header["subject"]?["kind"]), AefNode.String(header["subject"]?["version"]),
            AefNode.Time(header["endedAt"]), branch);
    }

    private static FormatException Bad(string actual) => new(
        $"Expected: intact sealed evidence with consistent suite identity. Actual: {actual}. Suggestions: verify the selected run and regenerate evidence with a matching declared manifest. Because: comparisons must use the identity bound to the sealed evidence.");
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Output;
using AgentEval.Results.Json;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;

namespace AgentEval.Results.Adapters.Reading;

/// <summary>Availability of one explicitly declared compliance artifact.</summary>
public enum AefComplianceArtifactState
{
    /// <summary>Locally captured, verified and parsed using the shared compliance reader.</summary>
    Available,
    /// <summary>Authorized redaction protects the artifact, even if bytes still exist.</summary>
    Withheld,
    /// <summary>The declaration references an external URI. The reader does not fetch it.</summary>
    ExternalReference,
    /// <summary>The declaration does not resolve to a captured subject of the run seal.</summary>
    NotCaptured,
    /// <summary>The declared blob exceeds the artifact limit.</summary>
    TooLarge,
    /// <summary>The captured bytes are not a supported, subject-bound compliance document.</summary>
    Invalid,
}

/// <summary>One producer-recorded control outcome. A null pass rate remains unmeasured.</summary>
public sealed record AefRecordedControl(string Id, string Title, string Status, double? PassRate);

/// <summary>Bounded compliance report facts without original JSON, notes or referenced content.</summary>
public sealed record AefRecordedCompliance(string Regulation, DateTimeOffset GeneratedAt, SourceRunRef ReportSource,
    EvidenceSummary Summary, IReadOnlyList<AefRecordedControl> Controls, bool IsRich);

/// <summary>One declaration in its recorded order, with facts present only for a verified local artifact.</summary>
public sealed record AefRunComplianceArtifact(string EvidenceId, AefComplianceArtifactState State, AefRecordedCompliance? Report);

public sealed partial class AefComplianceArtifactReader
{
    /// <summary>Inspects a selected run under its current trust policy. Only sealed and non-withheld local artifacts are read.</summary>
    public IReadOnlyList<AefRunComplianceArtifact> ReadSelected(string directory, string runHash, string snapshotDigest,
        TrustPolicy? policy = null, CancellationToken cancellationToken = default) =>
        AefRunFilesReader.ReadSelected(directory, runHash, snapshotDigest, policy, (folder, seal, documents, withheld) =>
        {
            const int maxDeclarations = 256;
            var declarations = documents.Evidence.Objects.Select(row => row.Value)
                .Where(item => AefNode.String(item["kind"]) == "compliance_artifact")
                .Take(maxDeclarations + 1).ToArray();
            if (declarations.Length > maxDeclarations) throw new AefLimitException("Compliance declaration limit exceeded.");
            var paths = seal.SubjectNames.ToHashSet(StringComparer.Ordinal);
            var subject = AefNode.String(documents.Run?["subject"]?["ref"]);
            var parsed = new List<AefComplianceDocument>();
            var rows = new List<AefRunComplianceArtifact>(declarations.Length);
            foreach (var artifact in declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = AefNode.String(artifact["evidenceId"])!;
                var link = artifact["link"];
                var digest = AefNode.String(link?["blob"]);
                if (digest is null)
                {
                    var state = AefNode.String(link?["uri"]) is null ? AefComplianceArtifactState.NotCaptured : AefComplianceArtifactState.ExternalReference;
                    rows.Add(new(id, state, null));
                    continue;
                }
                var hash = digest["sha256:".Length..];
                var path = AefRunFolder.BlobPath(hash);
                if (withheld.Contains(hash)) { rows.Add(new(id, AefComplianceArtifactState.Withheld, null)); continue; }
                if (!paths.Contains(path)) { rows.Add(new(id, AefComplianceArtifactState.NotCaptured, null)); continue; }
                if (folder.Size(path) > _maxArtifactBytes) { rows.Add(new(id, AefComplianceArtifactState.TooLarge, null)); continue; }

                AefComplianceDocument document;
                try { document = ReadDocument(folder.Read(path, _maxArtifactBytes), id, subject); }
                catch (InvalidDataException) { rows.Add(new(id, AefComplianceArtifactState.Invalid, null)); continue; }
                // Keep one inventory row per declaration, while refusing ambiguous reports as the existing reader does.
                AddDocument(parsed, document);
                var evidence = document.Evidence;
                rows.Add(new(id, AefComplianceArtifactState.Available, new(evidence.Regulation, evidence.GeneratedAt,
                    evidence.SourceRun, evidence.Summary, evidence.Controls.Select(control =>
                        new AefRecordedControl(control.Id, control.Title, control.Status, control.PassRate)).ToArray(), document.IsRich)));
            }
            return (IReadOnlyList<AefRunComplianceArtifact>)rows;
        }, cancellationToken);
}

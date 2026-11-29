// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json;
using System.Text.Json.Serialization;
using AgentEval.Indexing;
using AgentEval.Output;
using AgentEval.Results.Adapters.Reading;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    [Fact]
    public void RunCompliance_DeclaredArtifacts_PreserveControlRatesAndSeparateUnavailableReferences()
    {
        var run = WriteCompliance("compliance-local", includeOther: true);
        var result = RunFiles().ReadCompliance(FileBinding(run.Id));
        var rows = Assert.IsAssignableFrom<IReadOnlyList<AefRunComplianceArtifact>>(result.Data!.Data);
        Assert.Equal(new[] { "E-local", "E-external", "E-invalid" }, rows.Select(row => row.EvidenceId));
        Assert.Equal(AefComplianceArtifactState.Available, rows[0].State);
        var report = rows[0].Report!;
        Assert.Equal("gdpr", report.Regulation);
        Assert.Equal("local-report-run", report.ReportSource.RunId);
        Assert.Equal(0, report.Controls[0].PassRate);
        Assert.Null(report.Controls[1].PassRate);
        Assert.Equal(AefComplianceArtifactState.ExternalReference, rows[1].State);
        Assert.Equal(AefComplianceArtifactState.Invalid, rows[2].State);
        Assert.All(rows.Skip(1), row => Assert.Null(row.Report));
        var json = QueryReportJson.Encode(result).ToJsonString();
        Assert.DoesNotContain("external.invalid", json);
        Assert.DoesNotContain("internal-note", json);
        Assert.DoesNotContain(run.Directory, json);
        Assert.Throws<OperationCanceledException>(() => RunFiles().ReadCompliance(FileBinding(run.Id), new(true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunCompliance_AuthorizedRedaction_SuppressesTheReportBeforeAndAfterDeletion(bool remove)
    {
        var run = WriteCompliance("compliance-withheld");
        using var signer = EcdsaP256Signer.Generate();
        const string identity = "reviewer:compliance";
        var policy = new TrustPolicy([new TrustedKey(identity, signer.PublicKey, [TrustPolicy.Redact])]);
        var old = FileBinding(run.Id, policy);
        var service = RunFiles(policy);
        Assert.NotNull(Assert.Single(service.ReadCompliance(old).Data!.Data).Report);

        var overlay = AefOverlayWriter.Open(run.Directory);
        overlay.Append(new() { Kind = AefOverlayKind.Redact, Target = new() { Blob = run.Hash }, By = new(identity, AefAssurance.Signed),
            At = ViewAt.AddSeconds(1), Reason = "Local compliance privacy verification" });
        overlay.SealBatch(signer);
        if (remove) AefOverlayWriter.DeleteRedactedBlob(run.Directory, run.Hash, policy);
        Assert.Equal(!remove, File.Exists(Path.Combine(run.Directory, AefRunFolder.BlobPath(run.Hash))));

        var stale = service.ReadCompliance(old);
        Assert.Equal(QueryState.StaleCursor, stale.State);
        Assert.Null(stale.Data);
        var current = FileBinding(run.Id, policy);
        Assert.Equal(old.Run, current.Run);
        var withheld = Assert.Single(service.ReadCompliance(current).Data!.Data);
        Assert.Equal(new AefRunComplianceArtifact("E-local", AefComplianceArtifactState.Withheld, null), withheld);
        Assert.Equal("authority-changed", RunFiles().ReadCompliance(current).Code);
    }

    [Fact]
    public void RunCompliance_ConflictingClaimsAndStaleIndex_RefuseTheWholeSelection()
    {
        var run = WriteCompliance("compliance-conflict", conflict: true);
        var binding = FileBinding(run.Id);
        var service = RunFiles();
        var conflict = service.ReadCompliance(binding);
        Assert.Equal(QueryState.Unavailable, conflict.State);
        Assert.Null(conflict.Data);
        Write("new-source");
        var stale = service.ReadCompliance(binding);
        Assert.Equal("selection-changed", stale.Code);
        Assert.Null(stale.Data);
    }

    private (string Id, string Directory, string Hash) WriteCompliance(string name, bool includeOther = false, bool conflict = false)
    {
        var directory = Path.Combine(Root.Directory, name);
        var writer = AefRunWriter.Create(directory, new()
        {
            RunId = name, Producer = new() { Name = "local-compliance-proof", Version = "1" },
            Subject = new() { Ref = "agent:compliance-demo", Kind = AefSubjectKind.Agent, Version = "1" },
            StartedAt = Start, ContentCapture = AefContentCapture.Off, Execution = new() { TargetMode = AefTargetMode.Live },
        });
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        var subject = new SubjectIdentity(SubjectKind.Agent, "compliance-demo");
        var outcome = new ComplianceEvidence("1.0", "gdpr", subject, Start.AddSeconds(1), new("local-report-run", new string('a', 64)),
            [new("Art5", "Local zero-rate rule", "fail", 0, ["one"], "internal-note"), new("Art6", "Local unmeasured rule", "na", null, [], null)],
            new(2, 0, 0, 1, "fail"), new("1.0", null, "test:local-rule", "local"));
        string Add(string id, byte[] bytes)
        {
            var blob = writer.PutBlob(bytes);
            writer.AddEvidence(new() { EvidenceId = id, Kind = AefEvidenceKind.ComplianceArtifact, Link = AefEvidenceLink.ToBlob(blob) });
            return blob.Sha256;
        }
        var digest = Add("E-local", JsonSerializer.SerializeToUtf8Bytes(outcome, options));
        if (includeOther)
        {
            writer.AddEvidence(new() { EvidenceId = "E-external", Kind = AefEvidenceKind.ComplianceArtifact, Link = AefEvidenceLink.ToUri("https://external.invalid/evidence.json") });
            Add("E-invalid", "{}"u8.ToArray());
        }
        if (conflict)
            Add("E-conflict", JsonSerializer.SerializeToUtf8Bytes(outcome with { Summary = new(2, 1, 0, 0, "pass") }, options));
        writer.AddResult(new() { CaseId = "one", Path = "one", Evaluator = new("code:rule"), State = AefState.Failed, Evidence = ["E-local"] });
        writer.SetSummary(new() { Lanes = [] });
        writer.Close(AefRunStatus.Completed, Start.AddSeconds(1));
        AefSealer.Seal(directory);
        var id = _index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId, name, directory)).SourceId;
        return (id, directory, digest);
    }
}

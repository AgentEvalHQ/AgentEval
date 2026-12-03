// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Security.Cryptography;
using System.Text;
using AgentEval.Indexing;
using AgentEval.Results.Adapters.Reading;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    [Fact]
    public void RunFilesBind_IntactAbortedRunWithoutResultsOrGates_PreviewsExactBytesUntilIndexChanges()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "aborted-early");
        var directory = Path.Combine(Root.Directory, "aborted-early");
        foreach (var file in Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(directory, Path.GetRelativePath(fixture, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        var documents = AefRunDocuments.Read(AefRunFolder.Open(directory));
        Assert.Equal("aborted", documents.Status);
        Assert.Empty(documents.Results.Lines);
        Assert.Empty(documents.Gates.Lines);
        var source = new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId, "aborted-early", directory);
        Assert.Equal(IndexedVerification.Intact, source.Verification);
        var sourceId = _index.Upsert(source).SourceId;
        var indexed = new SqliteEvidenceSourceLookup(Options).Find(sourceId)!;
        var expected = new LineageBinding(indexed.InstanceId, indexed.Generation, indexed.Run!.RunHash!);

        var service = RunFiles();
        var selected = service.Bind(sourceId, expected);
        Assert.Equal(QueryState.Available, selected.State);
        var binding = Assert.IsType<RunFilesBinding>(selected.Data);
        Assert.Equal(expected, binding.Run);
        Assert.Equal(sourceId, binding.SourceId);
        var preview = service.Preview(binding, "run.json").Data!.Data;
        var exact = File.ReadAllBytes(Path.Combine(fixture, "run.json"));
        Assert.Equal(Encoding.UTF8.GetString(exact), preview.Text);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(exact)).ToLowerInvariant(), preview.Sha256);
        Assert.Empty(service.ReadCompliance(binding).Data!.Data);

        WriteRaw("advance-index", true, []);
        Assert.Equal("selection-changed", service.Bind(sourceId, expected).Code);
        Assert.Equal("selection-changed", service.Preview(binding, "run.json").Code);
        Assert.Null(service.ReadCompliance(binding).Data);
    }

    [Fact]
    public void RunFiles_ExactSealedDocuments_PagesAllPathsAndRefusesUnlistedPaths()
    {
        var run = WriteRaw("raw-pages", true, Enumerable.Range(0, 56).Select(i => Encoding.UTF8.GetBytes($"synthetic text {i}")).ToArray());
        var binding = FileBinding(run.Id);
        var service = RunFiles();
        var first = service.ReadPage(binding, 0).Data!.Data;
        var second = service.ReadPage(binding, AefRunFilesReader.PageSize).Data!.Data;
        var paths = first.Files.Concat(second.Files).Select(file => file.Path).ToArray();
        Assert.Equal(AefRunFilesReader.PageSize, first.Files.Count);
        Assert.Equal(first.Total, paths.Length);
        Assert.Equal(paths.Order(StringComparer.Ordinal).Distinct(), paths);

        var detail = service.Preview(binding, "summary.json").Data!;
        var exact = File.ReadAllBytes(Path.Combine(run.Directory, "summary.json"));
        Assert.Equal(binding, detail.Binding);
        Assert.Equal(new AefRunFile("summary.json", AefRunFileState.Text, exact.Length), detail.Data.File);
        Assert.Equal(Encoding.UTF8.GetString(exact), detail.Data.Text);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(exact)).ToLowerInvariant(), detail.Data.Sha256);
        Assert.DoesNotContain(run.Directory, QueryReportJson.Encode(detail).ToJsonString());
        foreach (var path in new[] { "../summary.json", "SUMMARY.JSON", "overlays/events.ndjson", "absent.json" })
        {
            var refusal = service.Preview(binding, path);
            Assert.Equal(QueryState.NotFound, refusal.State);
            Assert.Null(refusal.Data);
        }
        Assert.Throws<OperationCanceledException>(() => service.Preview(binding, "summary.json", new(true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunFiles_AuthorizedRedaction_SuppressesPresentOrDeletedBytes(bool delete)
    {
        var run = WriteRaw("raw-private", true, ["synthetic private text"u8.ToArray()]);
        var path = AefRunFolder.BlobPath(run.Blobs[0].Sha256);
        using var signer = EcdsaP256Signer.Generate();
        const string identity = "reviewer:raw";
        var policy = new TrustPolicy([new TrustedKey(identity, signer.PublicKey, [TrustPolicy.Redact])]);
        var service = RunFiles(policy);
        var original = FileBinding(run.Id, policy);
        Assert.Equal(original, service.Bind(original.SourceId, original.Run).Data);
        Assert.Equal("synthetic private text", service.Preview(original, path).Data!.Data.Text);

        var overlay = AefOverlayWriter.Open(run.Directory);
        overlay.Append(new() { Kind = AefOverlayKind.Redact, Target = new() { Blob = run.Blobs[0].Sha256 },
            By = new(identity, AefAssurance.Signed), At = ViewAt, Reason = "Synthetic raw-view privacy regression" });
        overlay.SealBatch(signer);
        if (delete) AefOverlayWriter.DeleteRedactedBlob(run.Directory, run.Blobs[0].Sha256, policy);
        Assert.Equal(!delete, File.Exists(Path.Combine(run.Directory, path)));
        var stale = service.Preview(original, path);
        Assert.Equal("raw-snapshot-changed", stale.Code);
        Assert.Null(stale.Data);

        var current = FileBinding(run.Id, policy);
        Assert.Equal(current, service.Bind(current.SourceId, current.Run).Data);
        var preview = service.Preview(current, path).Data!.Data;
        Assert.Equal(new AefRunFile(path, AefRunFileState.Withheld, null), preview.File);
        Assert.Null(preview.Text);
        Assert.Null(preview.Sha256);
        Assert.Contains(preview.File, service.ReadPage(current, 0).Data!.Data.Files);
        Assert.Equal("authority-changed", RunFiles().Preview(current, path).Code);
    }

    [Fact]
    public void RunFiles_BinaryOversizeAndTamper_ClearAllContent()
    {
        var run = WriteRaw("raw-types", true, [[0x80, 0x00], new byte[AefRunFilesReader.MaxPreviewBytes + 1]]);
        var binding = FileBinding(run.Id);
        var service = RunFiles();
        var binary = service.Preview(binding, AefRunFolder.BlobPath(run.Blobs[0].Sha256)).Data!.Data;
        var oversized = service.Preview(binding, AefRunFolder.BlobPath(run.Blobs[1].Sha256)).Data!.Data;
        Assert.Equal(AefRunFileState.NotText, binary.File.State);
        Assert.Equal(AefRunFileState.TooLarge, oversized.File.State);
        Assert.Null(binary.Text);
        Assert.Null(oversized.Text);
        File.AppendAllText(Path.Combine(run.Directory, "summary.json"), "\n");
        Assert.Equal(QueryState.Unavailable, service.Preview(binding, "summary.json").State);
        Assert.Null(service.ReadPage(binding, 0).Data);
        var off = WriteRaw("raw-capture-off", false, ["optional non-content artifact"u8.ToArray()]);
        var refusal = service.Preview(FileBinding(off.Id), AefRunFolder.BlobPath(off.Blobs[0].Sha256)).Data!.Data;
        Assert.Equal(AefRunFileState.CaptureOff, refusal.File.State);
        Assert.Null(refusal.Text);
        Assert.Equal(QueryState.StaleCursor, service.Preview(binding, "run.json").State);
    }

    private (string Id, string Directory, AefBlob[] Blobs) WriteRaw(string name, bool capture, byte[][] contents)
    {
        var directory = Path.Combine(Root.Directory, name);
        var writer = AefRunWriter.Create(directory, new()
        {
            RunId = name, Producer = new() { Name = "synthetic-raw-verification", Version = "1" },
            Subject = new() { Ref = "agent:synthetic", Kind = AefSubjectKind.Agent, Version = "1" },
            StartedAt = Start, ContentCapture = capture ? AefContentCapture.On : AefContentCapture.Off,
            Execution = new() { TargetMode = AefTargetMode.Mocked },
        });
        var blobs = contents.Select(content => writer.PutBlob(content)).ToArray();
        for (var i = 0; i < blobs.Length; i++)
            writer.AddEvidence(new() { EvidenceId = $"E-raw{i}", Kind = AefEvidenceKind.Other, Link = AefEvidenceLink.ToBlob(blobs[i]) });
        writer.AddResult(new() { CaseId = "one", Path = "one", Evaluator = new("code:raw"), State = AefState.Passed });
        writer.SetSummary(new() { Lanes = [] });
        writer.Close(AefRunStatus.Completed, Start.AddSeconds(1));
        AefSealer.Seal(directory);
        var id = _index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId, name, directory)).SourceId;
        return (id, directory, blobs);
    }

    private RunFilesBinding FileBinding(string id, TrustPolicy? policy = null)
    {
        var lookup = new SqliteEvidenceSourceLookup(Options);
        var graph = new LineageQueryService(lookup, new AefLineageReader(), [Root], policy).Read(new(id, ViewAt));
        Assert.True(graph.Data is not null, graph.Code);
        return new(id, graph.Data!.Binding, graph.Data.Graph.SnapshotDigest, graph.Data.Graph.PolicyDigest);
    }

    private RunFilesQueryService RunFiles(TrustPolicy? policy = null) => new(new SqliteEvidenceSourceLookup(Options), [Root], policy);
}

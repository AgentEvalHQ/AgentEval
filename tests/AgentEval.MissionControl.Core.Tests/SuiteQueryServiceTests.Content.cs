// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Signatures;
using AgentEval.Results.Writing;

namespace AgentEval.MissionControl.Core.Tests;

// Unit guards use writer-produced evidence. The separate MC live lane still requires actual provider calls.
public sealed partial class SuiteQueryServiceTests
{
    private ResultDetailQueryService ContentService(TrustPolicy? policy = null) =>
        new(new SqliteEvidenceSourceLookup(Options), new AefResultDetailReader(), [Root], policy);

    private SelectedResultDetail ReadCaptured(string id, TrustPolicy? policy = null, string at = "2026-10-14T00:00:00Z")
    {
        var result = new SqliteEvidenceDetailReader(Options).ReadResults(new(id)).Items.Single();
        var outcome = ContentService(policy).Result(id, result.ResultId, AefTime.Parse(at));
        Assert.Equal(QueryState.Available, outcome.State);
        return outcome.Data!;
    }

    [Fact]
    public void ResultContent_WriterCapturedText_PreservesExactOrderAndEmptyText()
    {
        using var writer = Writer(); writer.BindRoots([Root]);
        var id = WriteDefinition(writer, "captured", true, false, content:
            [new(AefEvidenceKind.Input, "What is 2 + 2?\n"), new(AefEvidenceKind.Output, "UNAVAILABLE"),
             new(AefEvidenceKind.Expected, "4"), new(AefEvidenceKind.Document, "")]);
        var result = ReadCaptured(id).Result;
        Assert.Equal(new[] { "input", "output", "expected", "document" }, result.Content.Select(x => x.Kind));
        Assert.Equal(new[] { "What is 2 + 2?\n", "UNAVAILABLE", "4", "" }, result.Content.Select(x => x.Text));
        Assert.All(result.Content, item => { Assert.Equal("available", item.Status); Assert.StartsWith("sha256:", item.Digest); });
        Assert.Equal(0, result.OmittedContentItems);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResultContent_AuthorizedRedaction_WithholdsPresentOrDeletedBlobEvenAtEarlierViewTime(bool deleteBlob)
    {
        using var writer = Writer(); writer.BindRoots([Root]);
        var id = WriteDefinition(writer, "redacted-content", true, false, content:
            [new(AefEvidenceKind.Output, "private captured answer")]);
        var before = ReadCaptured(id).Result.Content.Single();
        var hash = before.Digest!["sha256:".Length..];
        using var signer = EcdsaP256Signer.Generate();
        var directory = Path.Combine(Root.Directory, "redacted-content");
        var overlay = AefOverlayWriter.Open(directory);
        overlay.Append(new() { Kind = AefOverlayKind.Redact, Target = new() { Blob = hash },
            By = new("reviewer:privacy", AefAssurance.Signed), At = AefTime.Parse("2026-10-12T12:00:00Z"), Reason = "privacy test" });
        overlay.SealBatch(signer);
        if (deleteBlob) File.Delete(Path.Combine(directory, "blobs", "sha256", hash[..2], hash));
        var policy = new TrustPolicy([new TrustedKey("reviewer:privacy", signer.PublicKey, [TrustPolicy.Redact])]);
        var item = ReadCaptured(id, policy, at: "2026-10-02T00:00:00Z").Result.Content.Single();
        Assert.Equal("withheld", item.Status); Assert.Null(item.Text); Assert.Null(item.Bytes);
        Assert.Equal(before.Digest, item.Digest);
    }

    [Fact]
    public void ResultContent_TamperedBlob_RefusesWholeResultWithoutReturningText()
    {
        using var writer = Writer(); writer.BindRoots([Root]);
        var id = WriteDefinition(writer, "tampered-content", true, false, content: [new(AefEvidenceKind.Output, "measured answer")]);
        var captured = ReadCaptured(id);
        var hash = captured.Result.Content.Single().Digest!["sha256:".Length..];
        File.AppendAllText(Path.Combine(Root.Directory, "tampered-content", "blobs", "sha256", hash[..2], hash), "changed");
        var outcome = ContentService().Result(id, captured.Result.ResultId, AefTime.Parse(captured.Result.At));
        Assert.Equal(QueryState.Unavailable, outcome.State); Assert.Null(outcome.Data);
    }

    [Fact]
    public void ResultContent_OversizedText_DoesNotReturnTruncatedContentOrLoseVerdict()
    {
        using var writer = Writer(); writer.BindRoots([Root]);
        var id = WriteDefinition(writer, "large-content", true, false, content: [new(AefEvidenceKind.Output, new string('x', 65537))]);
        var result = ReadCaptured(id).Result; var item = Assert.Single(result.Content);
        Assert.Equal("too-large", item.Status); Assert.Null(item.Text); Assert.Equal(65537, item.Bytes);
        Assert.Equal("passed", result.SealedState);
    }

    [Fact]
    public void ResultContent_ItemAndTotalByteLimits_AreExplicit()
    {
        using var writer = Writer(); writer.BindRoots([Root]);
        var id = WriteDefinition(writer, "many-content", true, false,
            content: Enumerable.Range(0, 35).Select(_ => new AefTextEvidence(AefEvidenceKind.Document, new string('x', 65536))).ToArray());
        var result = ReadCaptured(id).Result;
        Assert.Equal(32, result.Content.Length); Assert.Equal(3, result.OmittedContentItems);
        Assert.Equal(4, result.Content.Count(x => x.Status == "available"));
        Assert.All(result.Content.Skip(4), item => { Assert.Equal("too-large", item.Status); Assert.Null(item.Text); });
    }

    [Fact]
    public void ResultContent_BinaryControlCharacter_IsNotPresentedAsReadableText()
    {
        using var writer = Writer(); writer.BindRoots([Root]);
        var id = WriteDefinition(writer, "binary-content", true, false, content: [new(AefEvidenceKind.Output, "before\0after")]);
        var item = Assert.Single(ReadCaptured(id).Result.Content);
        Assert.Equal("not-text", item.Status); Assert.Null(item.Text);
    }

    [Fact]
    public void ResultContent_CaptureOff_HasNoInventedAnswer()
    {
        using var writer = Writer(); writer.BindRoots([Root]);
        var id = WriteDefinition(writer, "no-content", true, false);
        var result = ReadCaptured(id).Result;
        Assert.Empty(result.Content); Assert.Equal(0, result.OmittedContentItems);
    }
}

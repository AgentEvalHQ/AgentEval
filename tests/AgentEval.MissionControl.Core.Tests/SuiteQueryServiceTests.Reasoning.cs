// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Indexing;
using AgentEval.Results;
using AgentEval.Results.Signatures;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class SuiteQueryServiceTests
{
    private string DirectReasoning(SqliteEvidenceIndexWriter index, string name, string text, int fullDocuments=0)
    {
        var content=Enumerable.Range(0,fullDocuments).Select(_=>new AefTextEvidence(AefEvidenceKind.Document,new string('x',65536)))
            .Append(new(AefEvidenceKind.JudgeReasoning,text)).ToArray();
        var id=WriteDefinition(index,name,true,false,content:content);var directory=Path.Combine(Root.Directory,name);
        var declaration=File.ReadAllLines(Path.Combine(directory,"evidence.ndjson")).Select(l=>JsonNode.Parse(l)!.AsObject()).Single(e=>(string?)e["kind"]=="judge_reasoning");
        var file=Path.Combine(directory,"results.ndjson");var result=JsonNode.Parse(File.ReadAllLines(file).Single())!.AsObject();
        result["reasoning"]=new JsonObject{["blob"]=declaration["link"]!["blob"]!.DeepClone(),["bytes"]=Encoding.UTF8.GetByteCount(text)};
        var references=result["evidence"]!.AsArray();var reasoningId=(string?)declaration["evidenceId"];
        var cited=references.Single(r=>(string?)r==reasoningId);references.Remove(cited);
        File.WriteAllText(file,result.ToJsonString()+"\n");File.Delete(Path.Combine(directory,"seal.json"));AefSealer.Seal(directory);
        index.Upsert(new AefIndexSourceReader(new SuiteIdentityReader()).Read(Root.RootId,name,directory));return id;
    }
    [Theory]
    [InlineData("Exact recorded reason.\n", "available")]
    [InlineData("", "available")]
    [InlineData("before\0after", "not-text")]
    public void ResultReasoning_DirectReference_PreservesExactTextOrTypedAbsence(string text,string status)
    {
        using var index=Writer();index.BindRoots([Root]);var id=DirectReasoning(index,"direct",text);
        var result=ReadCaptured(id).Result;var reasoning=Assert.IsType<VerifiedJudgeReasoning>(result.Reasoning);
        Assert.Empty(result.Content);Assert.Equal(status,reasoning.Status);Assert.Equal(Encoding.UTF8.GetByteCount(text),reasoning.DeclaredBytes);
        Assert.Equal(status=="available"?text:null,reasoning.Text);Assert.StartsWith("sha256:",reasoning.Digest);
    }
    [Fact]
    public void ResultReasoning_ItemAndCombinedTextBudgets_DoNotReturnTruncatedReasons()
    {
        using var index=Writer();index.BindRoots([Root]);
        var large=DirectReasoning(index,"large-reason",new string('y',65537));
        Assert.Equal("too-large",ReadCaptured(large).Result.Reasoning!.Status);Assert.Null(ReadCaptured(large).Result.Reasoning!.Text);
        var combined=DirectReasoning(index,"combined-reason","bounded reason",4);var result=ReadCaptured(combined).Result;
        Assert.Equal(4,result.Content.Count(c=>c.Status=="available"));Assert.Equal("too-large",result.Reasoning!.Status);Assert.Null(result.Reasoning.Text);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResultReasoning_AuthorizedRedaction_WithholdsPresentOrDeletedBlobAtEarlierViewTime(bool deleteBlob)
    {
        using var index=Writer();index.BindRoots([Root]);var id=DirectReasoning(index,"private-reason","private direct reasoning");
        var before=ReadCaptured(id).Result.Reasoning!;var hash=before.Digest[7..];var directory=Path.Combine(Root.Directory,"private-reason");
        using var signer=EcdsaP256Signer.Generate();var overlay=AefOverlayWriter.Open(directory);
        overlay.Append(new(){Kind=AefOverlayKind.Redact,Target=new(){Blob=hash},By=new("reviewer:reason",AefAssurance.Signed),At=AefTime.Parse("2026-10-12T12:00:00Z"),Reason="reasoning privacy guard"});overlay.SealBatch(signer);
        if(deleteBlob)File.Delete(Path.Combine(directory,"blobs","sha256",hash[..2],hash));
        var policy=new TrustPolicy([new TrustedKey("reviewer:reason",signer.PublicKey,[TrustPolicy.Redact])]);
        var reasoning=ReadCaptured(id,policy,"2026-10-02T00:00:00Z").Result.Reasoning!;
        Assert.Equal("withheld",reasoning.Status);Assert.Null(reasoning.Text);Assert.Equal(before.Digest,reasoning.Digest);
    }
    [Fact]
    public void ResultReasoning_TamperedBlob_RefusesTheWholeDetail()
    {
        using var index=Writer();index.BindRoots([Root]);var id=DirectReasoning(index,"tampered-reason","recorded reason");
        var detail=ReadCaptured(id);var hash=detail.Result.Reasoning!.Digest[7..];
        File.AppendAllText(Path.Combine(Root.Directory,"tampered-reason","blobs","sha256",hash[..2],hash),"tamper");
        var result=ContentService().Result(id,detail.Result.ResultId,AefTime.Parse(detail.Result.At));Assert.Equal(QueryState.Unavailable,result.State);Assert.Null(result.Data);
    }
}

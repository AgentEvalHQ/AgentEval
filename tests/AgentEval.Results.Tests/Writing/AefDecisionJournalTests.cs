using System.Security.Cryptography;
using System.Text.Json;
using AgentEval.Results.Ingestion;
using AgentEval.Results.Integrity;
using AgentEval.Results.Signatures;
using AgentEval.Results.Writing;

namespace AgentEval.Results.Tests.Writing;

public sealed class AefDecisionJournalTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = WriterRun.Start.AddDays(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private static WriterRun Run()
    {
        var run = new WriterRun(); run.WriteSmall(); AefSealer.Seal(run.Dir, WriterRun.Options()); return run;
    }
    private static AefDecisionIntent Intent(AefOverlayKind kind = AefOverlayKind.Approve, string? result = null) => new()
    {
        Kind = kind, Target = new() { Result = result }, Identity = "reviewer-1", Reason = "Reviewed the original recorded evidence",
        State = kind is AefOverlayKind.Override or AefOverlayKind.Adjudicate ? AefState.Warn : null,
        Expires = kind == AefOverlayKind.Waive ? AefTime.FromDateTimeOffset(WriterRun.Start.AddDays(2)) : null
    };
    private static string Result(WriterRun run) => run.Lines("results.ndjson")[0]["resultId"]!.GetValue<string>();
    private static void Same(IReadOnlyDictionary<string, byte[]> expected, WriterRun run)
    {
        var actual = run.Snapshot(); Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var f in expected) Assert.Equal(f.Value, actual[f.Key]);
    }

    [Theory]
    [InlineData(AefOverlayKind.Approve)] [InlineData(AefOverlayKind.Reject)] [InlineData(AefOverlayKind.Override)]
    [InlineData(AefOverlayKind.Adjudicate)] [InlineData(AefOverlayKind.Acknowledge)] [InlineData(AefOverlayKind.AcceptBaseline)] [InlineData(AefOverlayKind.Waive)]
    public void Record_EachPlannedAction_PreservesBaseAndProducesVerifiedFileOrder(AefOverlayKind kind)
    {
        using var run = Run(); var before = run.Snapshot(); var clock = new Clock(); var journal = new AefDecisionJournal(clock: clock);
        var intent = Intent(kind, Result(run)); var preview = journal.Preview(run.Dir, intent, scope: "selected-source/index-generation/subject/version/view");
        Same(before, run); Assert.False(Directory.Exists(run.Full("overlays"))); Assert.False(preview.SigningKeyTrusted);
        Assert.Equal("self-attested", preview.ExpectedVerifiedAssurance); Assert.DoesNotContain(run.Root, JsonSerializer.Serialize(preview));
        clock.Now += TimeSpan.FromSeconds(1); var receipt = journal.Record(run.Dir, preview);
        Assert.Equal(AefNames.Of(kind), receipt.Kind); Assert.Equal(1, receipt.Batch); Assert.Equal("self-attested", receipt.VerifiedAssurance);
        Assert.Equal(AefTime.FromDateTimeOffset(clock.Now).ToString(), receipt.At); Assert.NotEqual(receipt.SnapshotBefore, receipt.SnapshotAfter);
        Assert.Equal(preview.RunHash, receipt.RunHash); Assert.Equal(AefOutcome.Intact, run.Verify().Outcome);
        foreach (var file in before) Assert.Equal(file.Value, run.Read(file.Key));
        var line = Assert.Single(run.Lines("overlays/events.ndjson")); Assert.Equal(receipt.EventId, line["eventId"]!.GetValue<string>());
    }

    [Theory] [InlineData(AefOverlayKind.Acknowledge)] [InlineData(AefOverlayKind.AcceptBaseline)]
    public void Record_RequirementNoteKinds_RetainTheirSupportedTargetsWithoutChangingStates(AefOverlayKind kind)
    {
        using var run = Run(); var journal = new AefDecisionJournal(clock: new Clock());
        var preview = journal.Preview(run.Dir, Intent(kind) with { Target = new() { Requirement = "REQ-42" } });
        journal.Record(run.Dir, preview); var view = EffectiveView.Compute(run.Dir, WriterRun.Start.AddDays(1), null);
        Assert.Empty(view.Results); Assert.Empty(view.Reviews); Assert.Empty(view.Waivers);
    }

    [Fact]
    public void Preview_CancelOrUnconfiguredExpiry_WritesNoEvidenceAndCannotRetarget()
    {
        using var run = Run(); using var other = Run(); var before = run.Snapshot(); var journal = new AefDecisionJournal(clock: new Clock());
        var preview = journal.Preview(run.Dir, Intent()); Same(before, run);
        Assert.Equal("preview-mismatch", Assert.Throws<AefDecisionException>(() => new AefDecisionJournal().Record(run.Dir, preview)).Code);
        Assert.Equal("preview-mismatch", Assert.Throws<AefDecisionException>(() => journal.Record(other.Dir, preview)).Code);
        Same(before, run); Assert.False(Directory.Exists(other.Full("overlays")));
    }

    [Fact]
    public void Record_AnotherSealedDecisionSincePreview_RefusesWithoutAppending()
    {
        using var run = Run(); var journal = new AefDecisionJournal(clock: new Clock()); var saved = journal.Preview(run.Dir, Intent());
        journal.Record(run.Dir, journal.Preview(run.Dir, Intent(AefOverlayKind.Reject))); var afterOther = run.Snapshot();
        var error = Assert.Throws<AefDecisionException>(() => journal.Record(run.Dir, saved));
        Assert.Equal("snapshot-changed", error.Code); Assert.False(error.WriteMayHaveOccurred); Same(afterOther, run);
    }

    [Theory] [InlineData("preview")] [InlineData("waiver")] [InlineData("clock-backward")]
    public void Record_TimeChangesInsideGuard_RechecksAtTheCommitPoint(string mode)
    {
        using var run = Run(); var clock = new Clock(); var journal = new AefDecisionJournal(clock: clock);
        var intent = mode == "waiver" ? Intent(AefOverlayKind.Waive, Result(run)) with { Expires = clock.Now.AddSeconds(1) } : Intent();
        var preview = journal.Preview(run.Dir, intent); var before = run.Snapshot();
        var error = Assert.Throws<AefDecisionException>(() => journal.Record(run.Dir, preview, _ => clock.Now += mode == "clock-backward" ? TimeSpan.FromSeconds(-1) : mode == "waiver" ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(5)));
        Assert.False(error.WriteMayHaveOccurred); Same(before, run);
    }

    [Theory] [InlineData("reason")] [InlineData("identity")] [InlineData("unsupported")]
    [InlineData("state")] [InlineData("target")] [InlineData("scope")] [InlineData("expected")]
    public void Preview_InvalidOrUnboundedInputs_RefuseWithoutJournalChanges(string mode)
    {
        using var run = Run(); var before = run.Snapshot(); var journal = new AefDecisionJournal(clock: new Clock()); var intent = Intent();
        intent = mode switch { "reason" => intent with { Reason = new string('r', 4097) }, "identity" => intent with { Identity = new string('i', 257) },
            "unsupported" => intent with { Kind = AefOverlayKind.Annotate }, "state" => intent with { State = AefState.Passed },
            "target" => intent with { Target = new() { Result = "absent" } }, _ => intent };
        Assert.Throws<AefDecisionException>(() => journal.Preview(run.Dir, intent, mode == "expected" ? new(new string('f',64)) : null, mode == "scope" ? new string('s',4097) : null));
        Same(before, run);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public void Record_RequirementWaiver_SeparatesSigningClaimVerifiedIdentityAndScopedAuthority(bool trusted)
    {
        using var run = Run(); using var signer = EcdsaP256Signer.Generate();
        var policy = trusted ? new TrustPolicy([new TrustedKey("reviewer-1", signer.PublicKey, ["requirements:waive:REQ-42"])]) : TrustPolicy.Empty;
        var journal = new AefDecisionJournal(policy, signer, new Clock());
        var intent = Intent(AefOverlayKind.Waive) with { Target = new() { Requirement = "REQ-42" } };
        var preview = journal.Preview(run.Dir, intent); Assert.Equal(trusted, preview.SigningKeyTrusted); Assert.Equal("signed", preview.ClaimedAssurance);
        Assert.Equal(trusted, preview.ExpectedRequirementWaiverAuthorized);
        var receipt = journal.Record(run.Dir, preview); Assert.Equal(trusted ? "signed" : "self-attested", receipt.VerifiedAssurance);
        Assert.Equal(trusted, receipt.RequirementWaiverAuthorized); Assert.Empty(EffectiveView.Compute(run.Dir, WriterRun.Start.AddDays(1), policy).Results);
    }

    [Theory] [InlineData("identity")] [InlineData("reason")] [InlineData("target")]
    public void Preview_InvalidUnicode_RefusesRatherThanChangingTheIntendedText(string field)
    {
        using var run=Run();var before=run.Snapshot();var journal=new AefDecisionJournal(clock:new Clock());var intent=Intent();
        intent=field switch{"identity"=>intent with{Identity="\ud800"},"reason"=>intent with{Reason="\ud800"},_=>intent with{Target=new(){Requirement="\ud800"}}};
        Assert.Equal("invalid-input",Assert.Throws<AefDecisionException>(()=>journal.Preview(run.Dir,intent)).Code);Same(before,run);
    }

    [Fact]
    public void Record_SourceChangesInsideAuthorityGuard_RefusesWithoutAddingItsOwnEvent()
    {
        using var run=Run();var journal=new AefDecisionJournal(clock:new Clock());var preview=journal.Preview(run.Dir,Intent());
        var error=Assert.Throws<AefDecisionException>(()=>journal.Record(run.Dir,preview,_=>
        {var other=AefOverlayWriter.Open(run.Dir);other.Append(AefOverlayWriterTests.Approve("external-actor"));other.SealBatch();}));
        Assert.Equal("snapshot-changed",error.Code);Assert.False(error.WriteMayHaveOccurred);
        var only=Assert.Single(run.Lines("overlays/events.ndjson"));Assert.Equal("external-actor",only["by"]!["identity"]!.GetValue<string>());
    }

    [Theory] [InlineData("crypto")] [InlineData("timeout")] [InlineData("custom")]
    public void Record_FailedSigning_RetainsUnsealedForensicBytesAndRefusesAutomaticReuse(string failureKind)
    {
        using var run = Run(); using var key = EcdsaP256Signer.Generate(); var before = run.Snapshot();
        Exception failure=failureKind switch{"timeout"=>new TimeoutException("private failure detail"),"custom"=>new ApplicationException("private failure detail"),_=>new CryptographicException("private failure detail")};
        var journal = new AefDecisionJournal(signer: new Signer(key, _ => throw failure), clock: new Clock());
        var preview = journal.Preview(run.Dir, Intent()); var error = Assert.Throws<AefDecisionException>(() => journal.Record(run.Dir, preview));
        Assert.True(error.WriteMayHaveOccurred); Assert.Equal("write-incomplete", error.Code); Assert.DoesNotContain("private failure detail", error.Message);
        Assert.Single(run.Lines("overlays/events.ndjson")); Assert.False(File.Exists(run.Full("overlays/seal-0001.json")));
        foreach (var file in before) Assert.Equal(file.Value, run.Read(file.Key));
        var failed = run.Snapshot(); Assert.Throws<AefDecisionException>(() => journal.Record(run.Dir, preview)); Same(failed, run);
    }

    [Fact]
    public async Task Record_TwoCooperatingWriters_RefusesBusyThenStaleWithoutExtraEvents()
    {
        using var run = Run(); var first = new AefDecisionJournal(clock: new Clock()); var second = new AefDecisionJournal(clock: new Clock());
        var a = first.Preview(run.Dir, Intent()); var b = second.Preview(run.Dir, Intent(AefOverlayKind.Reject));
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var writing = Task.Run(() => first.Record(run.Dir, a, _ => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(20))); }));
        try { Assert.True(entered.Wait(TimeSpan.FromSeconds(20))); Assert.Equal("writer-busy", Assert.Throws<AefDecisionException>(() => second.Record(run.Dir,b)).Code); }
        finally { release.Set(); }
        Assert.Equal(1, (await writing).Batch); var saved = run.Snapshot();
        Assert.Equal("snapshot-changed", Assert.Throws<AefDecisionException>(() => second.Record(run.Dir,b)).Code); Same(saved,run);
        Assert.Single(run.Lines("overlays/events.ndjson"));
    }

    [Fact]
    public void Record_CancellationAtGuard_WritesNothingButCancellationAfterAppendReturnsVerifiedReceipt()
    {
        using var run = Run(); using var cancellation = new CancellationTokenSource(); var before = run.Snapshot();
        var journal = new AefDecisionJournal(clock: new Clock()); var preview = journal.Preview(run.Dir, Intent());
        Assert.ThrowsAny<OperationCanceledException>(() => journal.Record(run.Dir, preview, _ => cancellation.Cancel(), cancellation.Token)); Same(before,run);
        using var later = new CancellationTokenSource(); using var key = EcdsaP256Signer.Generate();
        journal = new AefDecisionJournal(signer:new Signer(key, bytes => { later.Cancel(); return key.Sign(bytes); }),clock:new Clock());
        preview = journal.Preview(run.Dir, Intent()); var receipt = journal.Record(run.Dir,preview,cancellationToken:later.Token);
        Assert.True(later.IsCancellationRequested); Assert.Equal(1,receipt.Batch); Assert.Equal(AefOutcome.Intact,run.Verify().Outcome);
    }

    [Fact]
    public void Preview_CaptureLimitAndUnsealedOrTamperedEvidence_KeepOriginalBytes()
    {
        using var run = Run(); var before = run.Snapshot();
        Assert.Equal("capture-limit",Assert.Throws<AefDecisionException>(() => new AefDecisionJournal(limits:new AefStagingOptions{MaxBytes=1,MaxFileBytes=1}).Preview(run.Dir,Intent())).Code); Same(before,run);
        var writer = AefOverlayWriter.Open(run.Dir); writer.Append(AefOverlayWriterTests.Approve("another-reviewer")); var tail = run.Snapshot();
        Assert.Throws<AefDecisionException>(() => new AefDecisionJournal().Preview(run.Dir,Intent())); Same(tail,run);
        File.AppendAllText(run.Full("results.ndjson")," "); var changed = run.Snapshot();
        Assert.Throws<AefDecisionException>(() => new AefDecisionJournal().Preview(run.Dir,Intent())); Same(changed,run);
    }

    private sealed class Signer(IAefSigner key, Func<byte[],byte[]> sign) : IAefSigner
    {
        public PublicKeyInfo PublicKey => key.PublicKey;
        public string KeyId => key.KeyId;
        public byte[] Sign(ReadOnlySpan<byte> message) => sign(message.ToArray());
    }
}

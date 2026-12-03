// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Indexing;
using AgentEval.Results.Suites;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class ComparisonQueryServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecordedExplanation_SealedGateOrResult_MatchesIndependentVerifiedQueries(bool gate)
    {
        var sourceId = gate ? LineageFixture().Id : WriteTrace("root-result").Id;
        var graph = Lineage().Read(new(sourceId, ViewAt)).Data!;
        var read = RecordedExplanations().Read(new(sourceId, ViewAt, graph.Binding));
        Assert.Equal(QueryState.Available, read.State);
        var bundle = Assert.IsType<RecordedExplanation>(read.Data);
        var suite = new SuiteQueryService(new SqliteEvidenceSourceLookup(Options), new SuiteIdentityReader(),
            new SuiteCompatibilityEvaluator(), [Root]).Identity(sourceId).Data!;
        Assert.Equal(QueryState.Available, bundle.Identity.State);
        Assert.Equal(QueryReportJson.Digest(suite), QueryReportJson.Digest(bundle.Identity.Data!));
        Assert.Equal(QueryReportJson.Digest(graph), QueryReportJson.Digest(bundle.Lineage));
        Assert.Equal(QueryReportJson.Digest(Overview().Read(sourceId, graph.Binding).Data!), QueryReportJson.Digest(bundle.Overview.Data!));
        Assert.Equal(gate ? "gate" : "result", bundle.Reference.Kind);
        Assert.Null(bundle.PreparedTrace);
        if (gate) Assert.Null(bundle.Detail);
        else
        {
            var detail = new ResultDetailQueryService(new SqliteEvidenceSourceLookup(Options),
                new AefResultDetailReader(), [Root]).Result(sourceId, bundle.Reference.Id, ViewAt).Data!;
            Assert.Equal(QueryReportJson.Digest(detail), QueryReportJson.Digest(bundle.Detail!));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecordedExplanation_AuthorityChangesBeforePublication_RefusesEveryProjection(bool sourceBytes)
    {
        var run = WriteTrace("live-source");
        var binding = Lineage().Read(new(run.Id, ViewAt)).Data!.Binding;
        var lookup = new ExplanationLookup(new SqliteEvidenceSourceLookup(Options), sourceBytes ? 2 : 3, () =>
        {
            if (!sourceBytes)
            {
                Write("index-generation-change");
                return;
            }
            var path = Path.Combine(run.Directory, "traces.otlp.jsonl");
            var lastWrite = File.GetLastWriteTimeUtc(path);
            var bytes = File.ReadAllBytes(path);
            bytes[^2] = (byte)' ';
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, lastWrite);
        });
        var answer = RecordedExplanations(lookup).Read(new(run.Id, ViewAt, binding));
        Assert.Equal(QueryState.StaleCursor, answer.State);
        Assert.Equal("selection-changed", answer.Code);
        Assert.Null(answer.Data);
    }

    private RecordedExplanationQueryService RecordedExplanations(IEvidenceSourceLookup? lookup = null) =>
        new(lookup ?? new SqliteEvidenceSourceLookup(Options), [Root]);

    private sealed class ExplanationLookup(IEvidenceSourceLookup inner, int onRead, Action callback) : IEvidenceSourceLookup
    {
        private int _reads;
        public EvidenceSourceSelection? Find(string sourceId, CancellationToken cancellationToken = default)
        {
            if (++_reads == onRead) callback();
            return inner.Find(sourceId, cancellationToken);
        }
    }
}

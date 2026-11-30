// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json.Nodes;
using AgentEval.Results.Runs;
using AgentEval.Results.Signatures;

namespace AgentEval.Results.Adapters.Reading;

/// <summary>Recorded header identity. Converter-supplied fields are named in the overview's import attribution.</summary>
public sealed record AefRunOverviewIdentity(string SubjectRef, string SubjectKind, string? SubjectVersion, string? Environment,
    string? SuiteRef, string? SuiteVersion, string? SuiteDigest, string Producer, string ProducerVersion,
    string TargetMode, string? Stimulus);

/// <summary>Recorded confidence interval. The reader does not compute or extrapolate an interval.</summary>
public sealed record AefRunOverviewInterval(double Low, double High, double Level, string? Method);

/// <summary>One declared summary lane entry with its original census, verdict and uncertainty.</summary>
public sealed record AefRunOverviewMeasure(string Lane, string Metric, string Path, long Measured, long Total, long NotMeasured,
    double? Value, string Verdict, string? Rule, string? Aggregate, long? K, double? StandardError, AefRunOverviewInterval? Interval);

/// <summary>One recorded role and model. Null counts and cost are distinct from zero and are never summed into estimates.</summary>
public sealed record AefRunOverviewUsage(string Role, string? Model, long? InputTokens, long? OutputTokens,
    long? CachedInputTokens, long? CacheWriteInputTokens, long? ReasoningOutputTokens, double? CostUsd, string? CostSource);

/// <summary>A producer's run-level judge declaration. Optional fields are absent unless the producer supplied them.</summary>
/// <param name="Model">The declared provider model name.</param>
/// <param name="Provider">The declared serving provider.</param>
/// <param name="Mode">The declared judging mode, including unfamiliar values accepted by the reader schema.</param>
/// <param name="PanelSize">The explicitly declared panel size.</param>
/// <param name="RubricDigest">The declared digest of the grading rubric.</param>
public sealed record AefRunOverviewJudge(string Model, string? Provider, string? Mode, int? PanelSize, string? RubricDigest);

/// <summary>Content-free immutable run facts from the sealed header and summary. Trust and effective review remain separate queries.</summary>
public sealed record AefRunOverview(string RunId, string RunHash, string Status, AefRunOverviewIdentity Identity,
    string? StartedAt, string? EndedAt, decimal? DurationSeconds, string? AbortReason, string? ImportedFrom,
    IReadOnlyList<string> AssertedFields, IReadOnlyList<AefRunOverviewMeasure> Measurements,
    IReadOnlyList<AefRunOverviewUsage> Usage, double? TotalCostUsd, string? TotalCostSource)
{
    /// <summary>The sealed run-level judge declarations in producer order.</summary>
    public IReadOnlyList<AefRunOverviewJudge> Judges { get; init; } = [];
}

/// <summary>Reads recorded run facts from a finite, owned, seal-verified snapshot.</summary>
public interface IAefRunOverviewReader
{
    /// <summary>Reads only an intact run with the expected seal. Captured content and external links are never returned.</summary>
    AefRunOverview Read(string directory, string expectedRunHash, CancellationToken cancellationToken = default);
}

/// <summary>Reuses the shared verified AEF document reader without copying result content into the detached report.</summary>
public sealed class AefRunOverviewReader : IAefRunOverviewReader
{
    private readonly TrustPolicy? _policy;

    /// <summary>Reads intact runs without an authority for withheld blobs.</summary>
    public AefRunOverviewReader() : this(null) { }

    /// <summary>Allows the supplied policy to verify withholding for the selected seal.</summary>
    public AefRunOverviewReader(TrustPolicy? policy) => _policy = policy;

    /// <inheritdoc />
    public AefRunOverview Read(string directory, string expectedRunHash, CancellationToken cancellationToken = default)
    {
        using var run = AefVerifiedRun.Open(directory, cancellationToken, 64L << 20, _policy);
        if (run.Info.Integrity != "intact" || run.Info.RunHash != expectedRunHash)
            throw new InvalidDataException("Expected: the selected intact sealed run. Actual: integrity or seal mismatch. Suggestions: reverify the selected run. Because: run facts belong to one exact seal.");
        return Project(run.Documents, run.Info, expectedRunHash, cancellationToken);
    }

    internal static AefRunOverview Project(AefRunDocuments documents, AefRunReadInfo info,
        string expectedRunHash, CancellationToken cancellationToken)
    {
        var header = documents.Run!;
        var summary = documents.Summary;
        var asserted = info.Asserted;
        var start = asserted.Contains("startedAt", StringComparer.Ordinal) ? null : AefNode.Time(header["startedAt"]);
        var end = asserted.Contains("endedAt", StringComparer.Ordinal) ? null : AefNode.Time(header["endedAt"]);
        var elapsed = start is { } started && end is { } ended
            ? ended.Seconds - started.Seconds + (ended.Nanoseconds - started.Nanoseconds) / 1_000_000_000m : (decimal?)null;
        var identity = new AefRunOverviewIdentity(info.SubjectRef, ReadText(header, "subject", "kind")!,
            ReadText(header, "subject", "version"), ReadText(header, "subject", "environment"),
            ReadText(header, "suite", "ref"), ReadText(header, "suite", "version"), ReadText(header, "suite", "digest"),
            ReadText(header, "producer", "name")!, ReadText(header, "producer", "version")!,
            ReadText(header, "execution", "targetMode")!, ReadText(header, "execution", "stimulus"));
        var measurements = new List<AefRunOverviewMeasure>();
        foreach (var lane in AefNode.Objects(summary?["lanes"]))
        {
            foreach (var entry in AefNode.Objects(lane["metrics"]))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var interval = entry["ci"] is JsonObject ci ? new AefRunOverviewInterval(AefNode.Number(ci["low"])!.Value,
                    AefNode.Number(ci["high"])!.Value, AefNode.Number(ci["level"])!.Value, ReadText(ci, "method")) : null;
                measurements.Add(new(ReadText(lane, "lane")!, ReadText(entry, "metric")!, ReadText(entry, "path")!,
                    Count(entry["n"])!.Value, Count(entry["N"])!.Value, Count(entry["notMeasured"])!.Value,
                    AefNode.Number(entry["value"]), ReadText(entry, "verdict")!, ReadText(entry, "rule"),
                    ReadText(entry, "aggregate", "method"), Count(AefNode.At(entry, "aggregate", "k")),
                    AefNode.Number(entry["stderr"]), interval));
            }
        }
        var usage = AefNode.Objects(summary?["usage"]).Select(row => new AefRunOverviewUsage(ReadText(row, "role")!, ReadText(row, "model"),
            Count(row["gen_ai.usage.input_tokens"]), Count(row["gen_ai.usage.output_tokens"]),
            Count(row["gen_ai.usage.cache_read.input_tokens"]), Count(row["gen_ai.usage.cache_write.input_tokens"]),
            Count(row["gen_ai.usage.reasoning.output_tokens"]), AefNode.Number(row["costUsd"]), ReadText(row, "costSource"))).ToArray();
        var judges = AefNode.Objects(header["judges"]).Select(judge => new AefRunOverviewJudge(
            ReadText(judge, "model")!, ReadText(judge, "provider"), ReadText(judge, "mode"),
            (int?)Count(judge["panelSize"]), ReadText(judge, "rubricDigest"))).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        return new(info.RunId, expectedRunHash, info.Status, identity, start?.ToString(), end?.ToString(), elapsed,
            info.AbortReason, ReadText(header, "imported", "from"), Array.AsReadOnly(asserted.ToArray()), measurements.AsReadOnly(),
            Array.AsReadOnly(usage), AefNode.Number(AefNode.At(summary, "cost", "totalUsd")), ReadText(summary, "cost", "source"))
        {
            Judges = Array.AsReadOnly(judges),
        };
    }

    private static long? Count(JsonNode? node) => (long?)AefNode.Number(node);
    private static string? ReadText(JsonNode? node, params string[] path) => AefNode.String(AefNode.At(node, path));
}

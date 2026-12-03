// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentEval.Indexing;
using AgentEval.MissionControl.Core;
using AgentEval.Results;
using AgentEval.Results.Json;
using AgentEval.Results.Requirements;
using AgentEval.Results.Signatures;
using AgentEval.Results.Suites;
using AgentEval.Results.Adapters.Comparison;
using AgentEval.Output;

namespace AgentEval.Cli.Commands;

/// <summary>Read-only indexed queries shared with native/remote clients, with explicit authority and snapshot expectations.</summary>
internal static class EvidenceCommand
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    internal sealed record Request
    {
        internal string Verb { get; init; } = "sources";
        internal required string Index { get; init; }
        internal string[] RootIds { get; init; } = [];
        internal string[] RootPaths { get; init; } = [];
        internal string[] SourceIds { get; init; } = [];
        internal string? ResultId { get; init; }
        internal string? Catalogue { get; init; }
        internal string? Policy { get; init; }
        internal string[] CheckpointConfigs { get; init; } = [];
        internal string? CheckpointId { get; init; }
        internal string? Subject { get; init; }
        internal string? Version { get; init; }
        internal string? At { get; init; }
        internal int PageSize { get; init; } = 50;
        internal string? Cursor { get; init; }
        internal string? ExpectedInstance { get; init; }
        internal long? ExpectedGeneration { get; init; }
        internal string? ExpectedCatalogue { get; init; }
        internal string? ExpectedPolicy { get; init; }
        internal string? ExpectedManifest { get; init; }
        internal string? ExpectedData { get; init; }
        internal bool Strict { get; init; }
        internal bool IncludeTradeOff { get; init; }
        internal bool IncludeComparableSubset { get; init; }
        internal string? ExpectedBaselineRun { get; init; }
        internal string? ExpectedCandidateRun { get; init; }
        internal string? ExpectedRun { get; init; }
    }
    private sealed record Outcome(QueryState State, string? Code, object? Data);
    private sealed record Selection(string InstanceId, long Generation);

    internal static Command Create()
    {
        var group = new Command("evidence", "Read bounded indexed evidence and verified governance data; never initialize an index or run an agent.");
        foreach (var verb in new[] { "sources", "results", "metrics", "spans", "fields", "suite", "result", "requirements", "checkpoints", "checkpoint", "compare", "lineage", "trace" })
        {
            var command = new Command(verb, "Read one bounded " + verb + " outcome. Availability is separate from an evaluation verdict.");
            var index = new Option<string>("--index") { Description = "Absolute existing derived index path; a missing index is never created." };
            var roots = new Option<string[]>("--root-id") { Description = "Explicit allowed root IDs, paired in order with --root-path.", Arity = ArgumentArity.OneOrMore };
            var paths = new Option<string[]>("--root-path") { Description = "Absolute allowed AEF root paths, paired with --root-id.", Arity = ArgumentArity.OneOrMore };
            var sources = new Option<string[]>("--source-id") { Description = "Exact selected indexed source IDs.", Arity = ArgumentArity.OneOrMore };
            var result = new Option<string?>("--result-id") { Description = "Exact result ID for result detail or an optional recorded trace link." };
            var catalogue = new Option<string?>("--catalogue") { Description = "Absolute requirement catalogue JSON/YAML file; never inferred." };
            var policy = new Option<string?>("--policy") { Description = "Absolute caller-owned public trust policy; absent trusts no signer." };
            var checkpoints = new Option<string[]>("--checkpoint-config") { Description = "Repeat closed JSON {id,manifest,envelope?} with absolute references (maximum 16).", Arity = ArgumentArity.OneOrMore };
            var checkpoint = new Option<string?>("--checkpoint-id") { Description = "Exact configured checkpoint alias." };
            var subject = new Option<string?>("--subject") { Description = "Exact subject reference for requirements." };
            var version = new Option<string?>("--version") { Description = "Exact subject version; never latest." };
            var at = new Option<string?>("--at") { Description = "Explicit RFC 3339 UTC view time." };
            var page = new Option<int>("--page-size") { Description = "Finite inventory/detail page size, 1..500.", DefaultValueFactory = _ => 50 };
            var cursor = new Option<string?>("--cursor") { Description = "Explicit continuation; never followed automatically." };
            var instance = new Option<string?>("--expect-instance") { Description = "Refuse if the index instance differs from the selected snapshot." };
            var generation = new Option<long?>("--expect-generation") { Description = "Refuse if the index generation differs; use with --expect-instance." };
            var catalogueDigest = new Option<string?>("--expect-catalogue") { Description = "Expected exact catalogue source SHA-256." };
            var policyDigest = new Option<string?>("--expect-policy") { Description = "Expected semantic trust-policy SHA-256." };
            var manifestDigest = new Option<string?>("--expect-manifest") { Description = "Expected manifest SHA-256 of the selected checkpoint." };
            var dataDigest = new Option<string?>("--expect-data") { Description = "Expected query-report-json/1 SHA-256; refuse changed report/overlay data." };
            var strict = new Option<bool>("--strict") { Description = "For compare, refuse every unpinned comparison axis as well as mismatches." };
            var tradeOff = new Option<bool>("--trade-off") { Description = "For compare, include verified operational measurements for the selected cases." };
            var comparableSubset = new Option<bool>("--comparable-subset") { Description = "For compare, include only eligible case-level differences in a separate section. The whole-pair verdict and exit code still apply." };
            var baselineRun = new Option<string?>("--expect-baseline-run") { Description = "Exact baseline seal hash; use with candidate hash and index revision expectations." };
            var candidateRun = new Option<string?>("--expect-candidate-run") { Description = "Exact candidate seal hash; two --source-id values are baseline then candidate." };
            var runHash = new Option<string?>("--expect-run") { Description = "For lineage/trace, exact selected seal hash; use with index revision expectations." };
            var argumentsFile = new Option<string?>("--arguments-file") { Description = "Absolute bounded JSON with schemaVersion string 1 and arguments array of flags; avoids shell/command-line length limits." };
            var json = new Option<bool>("--json") { Description = "Compact JSON outcome; otherwise indented JSON. No data is emitted on refusal." };
            foreach (var option in new Option[] { index, roots, paths, sources, result, catalogue, policy, checkpoints, checkpoint, subject, version, at, page, cursor,
                instance, generation, catalogueDigest, policyDigest, manifestDigest, dataDigest, strict, tradeOff, comparableSubset, baselineRun, candidateRun, runHash, argumentsFile, json }) command.Add(option);
            command.SetAction((ParseResult parsed, CancellationToken token) =>
            {
                if (parsed.GetValue(argumentsFile) is { } file)
                {
                    try
                    {
                        if (parsed.CommandResult.Children.OfType<OptionResult>().Any(o => !o.Implicit && o.Option != argumentsFile && o.Option != json))
                            return Task.FromResult(ArgumentsError(Console.Out));
                        parsed = command.Parse(ReadArgumentsFile(file));
                        if (parsed.Errors.Count > 0 || parsed.CommandResult.Command != command)
                            return Task.FromResult(ArgumentsError(Console.Out));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or AefReadException or ArgumentException or InvalidOperationException)
                    { return Task.FromResult(ArgumentsError(Console.Out)); }
                }
                return Task.FromResult(Run(new Request
                {
                Verb = verb, Index = parsed.GetValue(index)!, RootIds = parsed.GetValue(roots) ?? [], RootPaths = parsed.GetValue(paths) ?? [],
                SourceIds = parsed.GetValue(sources) ?? [], ResultId = parsed.GetValue(result), Catalogue = parsed.GetValue(catalogue), Policy = parsed.GetValue(policy),
                CheckpointConfigs = parsed.GetValue(checkpoints) ?? [], CheckpointId = parsed.GetValue(checkpoint), Subject = parsed.GetValue(subject), Version = parsed.GetValue(version),
                At = parsed.GetValue(at), PageSize = parsed.GetValue(page), Cursor = parsed.GetValue(cursor), ExpectedInstance = parsed.GetValue(instance), ExpectedGeneration = parsed.GetValue(generation),
                ExpectedCatalogue = parsed.GetValue(catalogueDigest), ExpectedPolicy = parsed.GetValue(policyDigest), ExpectedManifest = parsed.GetValue(manifestDigest), ExpectedData = parsed.GetValue(dataDigest),
                Strict = parsed.GetValue(strict), IncludeTradeOff = parsed.GetValue(tradeOff), IncludeComparableSubset = parsed.GetValue(comparableSubset),
                ExpectedBaselineRun = parsed.GetValue(baselineRun), ExpectedCandidateRun = parsed.GetValue(candidateRun), ExpectedRun = parsed.GetValue(runHash)
                }, Console.Out, token, parsed.GetValue(json)));
            });
            group.Add(command);
        }
        return group;
    }

    internal static string[] ReadArgumentsFile(string path)
    {
        using var input = File.OpenRead(Absolute(path));
        const int maximum = 4 << 20;
        if (input.Length > maximum) throw new ArgumentException("Query arguments file exceeds 4 MiB.");
        using var buffer = new MemoryStream(); var block = new byte[8192]; int count;
        while ((count = input.Read(block, 0, Math.Min(block.Length, maximum + 1 - (int)buffer.Length))) > 0)
        { buffer.Write(block, 0, count); if (buffer.Length > maximum) throw new ArgumentException("Query arguments file exceeds 4 MiB."); }
        var node = AefJsonReader.ParseDocument(buffer.ToArray());
        if (node.Any(p => p.Key is not ("schemaVersion" or "arguments")) || (string?)node["schemaVersion"] != "1" || node["arguments"] is not JsonArray array || array.Count > 2048)
            throw new ArgumentException("Invalid query arguments document.");
        var tokens = array.Select(n => (string?)n ?? throw new ArgumentException("Argument must be a string.")).ToArray();
        if (tokens.Any(t => t.Length > 65536 || t.Contains('\0') || t.StartsWith('@') || t is "--arguments-file" or "--help" or "-h" || t.StartsWith("--arguments-file=", StringComparison.Ordinal)))
            throw new ArgumentException("Nested files/help or overlong arguments are refused.");
        return tokens;
    }
    private static int ArgumentsError(TextWriter output)
    {
        output.WriteLine(JsonSerializer.Serialize(new { state = QueryState.InvalidRequest, code = "invalid-arguments-file", data = (object?)null, index = (object?)null }, Json));
        return ExitCodes.UsageError;
    }

    internal static int Run(Request request, TextWriter output, CancellationToken token = default, bool compact = true)
    {
        Selection? selected = null;
        int Emit(Outcome result)
        {
            output.WriteLine(JsonSerializer.Serialize(new { result.State, result.Code, Data = result.Data is null ? null : QueryReportJson.Encode(result.Data), Index = selected }, new JsonSerializerOptions(Json) { WriteIndented = !compact }));
            if (result.State == QueryState.Available && result.Data is VerifiedComparisonReport { Verdict: ComparisonVerdict.Incomparable })
                return ExitCodes.Incomparable;
            return result.State switch { QueryState.Available or QueryState.Empty => ExitCodes.Success,
                QueryState.InvalidRequest or QueryState.ResourceLimit or QueryState.NotConfigured => ExitCodes.UsageError, _ => ExitCodes.RuntimeError };
        }
        try
        {
            token.ThrowIfCancellationRequested();
            if (request.RootIds.Length != request.RootPaths.Length || request.RootIds.Length > 256 || request.CheckpointConfigs.Length > 16 || request.SourceIds.Length > 8 ||
                (request.ExpectedInstance is null) != (request.ExpectedGeneration is null) || request.ExpectedGeneration < 0 ||
                (request.ExpectedBaselineRun is null) != (request.ExpectedCandidateRun is null) || request.ExpectedBaselineRun is not null && request.ExpectedInstance is null ||
                request.ExpectedRun is not null && request.ExpectedInstance is null)
                return Emit(new(QueryState.InvalidRequest, "invalid-query-configuration", null));
            var paged = request.Verb is "sources" or "results" or "metrics" or "spans" or "fields";
            if (request.Verb is "sources" or "checkpoints" && request.SourceIds.Length != 0 ||
                request.Verb is "suite" or "result" or "results" or "metrics" or "spans" or "fields" or "lineage" or "trace" && request.SourceIds.Length != 1 ||
                request.Verb == "compare" && request.SourceIds.Length != 2 ||
                request.Verb != "compare" && (request.Strict || request.IncludeTradeOff || request.IncludeComparableSubset ||
                    request.ExpectedBaselineRun is not null || request.ExpectedCandidateRun is not null) ||
                request.Verb is not ("lineage" or "trace") && request.ExpectedRun is not null ||
                !paged && (request.Cursor is not null || request.PageSize != 50) ||
                request.Verb is not ("result" or "trace") && request.ResultId is not null ||
                request.Verb != "requirements" && (request.Subject is not null || request.Version is not null) ||
                request.Verb is not ("requirements" or "result" or "checkpoint" or "lineage" or "trace") && request.At is not null ||
                request.Verb != "checkpoint" && (request.CheckpointId is not null || request.ExpectedManifest is not null))
                return Emit(new(QueryState.InvalidRequest, "irrelevant-query-selector", null));
            var options = new EvidenceIndexOptions { DatabasePath = Absolute(request.Index) };
            var roots = request.RootIds.Select((id, i) => new EvidenceIndexRoot(id, Absolute(request.RootPaths[i]), IndexedEvidenceKind.Aef)).ToArray();
            if (roots.Length == 0 && (request.Catalogue is not null || request.Policy is not null || request.CheckpointConfigs.Length > 0))
                return Emit(new(QueryState.InvalidRequest, "authority-needs-allowed-roots", null));
            if (roots.Length > 0) _ = new EvidenceIndexRootPlanner().Plan(roots, cancellationToken: token);
            var policy = request.Policy is null ? null : TrustPolicy.Parse(Read(request.Policy));
            var catalogue = request.Catalogue is null ? null : RequirementCatalogueFile.Read(Absolute(request.Catalogue));
            var checkpoints = request.CheckpointConfigs.Select(ReadCheckpoint).ToArray();
            if (request.ExpectedCatalogue is { } cd && cd != catalogue?.Digest || request.ExpectedPolicy is { } pd && pd != RequirementEvidenceReader.PolicyDigest(policy))
                return Emit(new(QueryState.InvalidRequest, "authority-changed", null));
            if (request.ExpectedManifest is { } md && md != checkpoints.SingleOrDefault(c => c.Descriptor.Id == request.CheckpointId)?.Descriptor.ManifestDigest)
                return Emit(new(QueryState.InvalidRequest, "checkpoint-changed", null));
            IEvidenceQueryService evidence = new EvidenceQueryService(new SqliteEvidenceSourceReader(options), new SqliteEvidenceDetailReader(options));
            var before = evidence.Sources(new(PageSize: 1), token);
            if (before.Data is null) return Emit(new(before.State, before.Code, null));
            selected = new(before.Data.InstanceId, before.Data.Generation);
            if (request.ExpectedInstance is not null && (request.ExpectedInstance != selected.InstanceId || request.ExpectedGeneration != selected.Generation))
                return Emit(new(QueryState.StaleCursor, "selection-changed", null));
            var lookup = new SqliteEvidenceSourceLookup(options);
            ISuiteQueryService suites = roots.Length == 0 ? new SuiteQueryService() : new SuiteQueryService(lookup, new SuiteIdentityReader(policy), new SuiteCompatibilityEvaluator(), roots);
            IResultDetailQueryService details = roots.Length == 0 ? new ResultDetailQueryService() : new ResultDetailQueryService(lookup, new AefResultDetailReader(), roots, policy);
            IComparisonQueryService comparisons = roots.Length == 0 ? new ComparisonQueryService() : new ComparisonQueryService(lookup,
                new BoundedAefComparisonReader(new AefComparisonReader(), new SuiteIdentityReader()), new SuiteCompatibilityEvaluator(), roots);
            ILineageQueryService lineage = roots.Length == 0 ? new LineageQueryService() : new LineageQueryService(lookup,new AefLineageReader(),roots,policy);
            ITraceQueryService traces = roots.Length == 0 ? new TraceQueryService() : new TraceQueryService(lookup,new AefTraceReader(),roots,policy);
            IGovernanceQueryService governance = catalogue is null ? new GovernanceQueryService() : new GovernanceQueryService(lookup,
                new BoundedRequirementEvidenceReader(new RequirementEvidenceReader(historicalDecisions: true)), new RequirementStatusResolver(), catalogue, roots, policy);
            ICheckpointQueryService checkpoint = checkpoints.Length == 0 ? new CheckpointQueryService() : new CheckpointQueryService(lookup, new BoundedCheckpointReader(), checkpoints, roots, policy);
            string Source() => request.SourceIds.Length == 1 ? request.SourceIds[0] : throw new ArgumentException("One exact source ID is required.");
            AefTime Time() => AefTime.Parse(request.At ?? throw new ArgumentException("An explicit view time is required."));
            var answer = request.Verb switch
            {
                "sources" => Wrap(evidence.Sources(new(PageSize: request.PageSize, Cursor: request.Cursor), token)),
                "results" => Wrap(evidence.Results(new(Source(), request.PageSize, request.Cursor), token)),
                "metrics" => Wrap(evidence.Metrics(new(Source(), request.PageSize, request.Cursor), token)),
                "spans" => Wrap(evidence.Spans(new(Source(), request.PageSize, request.Cursor), token)),
                "fields" => Wrap(evidence.Fields(new(Source(), request.PageSize, request.Cursor), token)),
                "suite" => Wrap(suites.Identity(Source(), token)),
                "result" => Wrap(details.Result(Source(), request.ResultId ?? "", Time(), token)),
                "lineage" => Wrap(lineage.Read(new(Source(),Time(),request.ExpectedRun is null?null:
                    new(request.ExpectedInstance!,request.ExpectedGeneration!.Value,request.ExpectedRun)),token)),
                "trace" => Wrap(traces.Read(new(Source(),Time(),request.ResultId,request.ExpectedRun is null?null:
                    new(request.ExpectedInstance!,request.ExpectedGeneration!.Value,request.ExpectedRun)),token)),
                "compare" => Wrap(comparisons.Compare(new(request.SourceIds[0], request.SourceIds[1], request.Strict,
                    request.ExpectedBaselineRun is null ? null : new(request.ExpectedInstance!, request.ExpectedGeneration!.Value, request.ExpectedBaselineRun, request.ExpectedCandidateRun!))
                    { IncludeTradeOff = request.IncludeTradeOff, IncludeComparableSubset = request.IncludeComparableSubset }, token)),
                "requirements" => Wrap(governance.Status(new(request.Subject ?? "", request.Version ?? ""), request.SourceIds, Time(), token)),
                "checkpoints" => Wrap(checkpoint.List(token)),
                "checkpoint" => Wrap(checkpoint.Explain(request.CheckpointId ?? "", request.SourceIds, Time(), token)),
                _ => new Outcome(QueryState.InvalidRequest, "unknown-query", null)
            };
            // Index revisions are checked around all work, including reports whose detached model has no index field.
            var after = evidence.Sources(new(PageSize: 1), token);
            if (after.Data is null) return Emit(new(after.State, after.Code, null));
            if (selected.InstanceId != after.Data.InstanceId || selected.Generation != after.Data.Generation)
                return Emit(new(QueryState.StaleCursor, "selection-changed", null));
            if (answer.Data is not null && request.ExpectedData is { } expected && QueryReportJson.Digest(answer.Data) != expected)
                return Emit(new(QueryState.StaleCursor, "query-data-changed", null));
            return Emit(answer);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return Emit(new(QueryState.Unavailable, "query-cancelled", null)); }
        catch (Exception error) when (error is FormatException or AefReadException or ArgumentException or InvalidOperationException)
        { return Emit(new(QueryState.InvalidRequest, "invalid-query-configuration", null)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EvidenceIndexException)
        { return Emit(new(QueryState.Unavailable, "query-unavailable", null)); }
    }
    private static Outcome Wrap<T>(QueryResult<T> result) where T : class => new(result.State, result.Code, result.Data);
    private static string Absolute(string path) => Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : throw new ArgumentException("An absolute path is required.");
    private static byte[] Read(string path) => RequirementCatalogueFile.ReadBytes(Absolute(path));
    private static ConfiguredCheckpoint ReadCheckpoint(string json)
    {
        if (json.Length > 64 * 1024) throw new ArgumentException("Checkpoint configuration exceeds its bound.");
        var node = AefJsonReader.ParseDocument(Encoding.UTF8.GetBytes(json));
        if (node.Any(p => p.Key is not ("id" or "manifest" or "envelope"))) throw new ArgumentException("Unknown checkpoint configuration member.");
        var id = (string?)node["id"] ?? throw new ArgumentException("Checkpoint ID is required.");
        var manifest = (string?)node["manifest"] ?? throw new ArgumentException("Checkpoint manifest is required.");
        var envelope = (string?)node["envelope"];
        return new(id, Read(manifest), envelope is null ? (ReadOnlyMemory<byte>?)null : Read(envelope));
    }
}

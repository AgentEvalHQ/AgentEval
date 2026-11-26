// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Indexing;
using AgentEval.MissionControl.Core;
using AgentEval.Results;
using AgentEval.Results.Requirements;
using AgentEval.Results.Signatures;
using AgentEval.Results.Suites;
using AgentEval.Results.Writing;

namespace AgentEval.Cli.Commands;

internal static partial class DecideCommand
{
    // Explicit selectors, not a serialized journal capability or filesystem authorization.
    internal sealed record IndexedSelection
    {
        internal string? Index { get; init; }
        internal string[] RootIds { get; init; } = [];
        internal string[] RootPaths { get; init; } = [];
        internal string? SourceId { get; init; }
        internal string? ExpectedInstance { get; init; }
        internal long? ExpectedGeneration { get; init; }
        internal string? Subject { get; init; }
        internal string? Version { get; init; }
        internal string? At { get; init; }
        internal string? Catalogue { get; init; }
        internal string? ExpectedCatalogue { get; init; }
    }

    private sealed record ConfiguredDecision(IDecisionCommandService Service, SelectedDecisionPreview Ticket, string? CatalogueDigest);

    private static Func<ParseResult, IndexedSelection?> AddIndexedOptions(Command command)
    {
        var index = new Option<string?>("--index") { Description = "Existing absolute index path. Selects configured-source mode; never creates or refreshes an index." };
        var roots = new Option<string[]>("--root-id") { Arity = ArgumentArity.OneOrMore, Description = "Explicit allowed root IDs, paired with --root-path." };
        var paths = new Option<string[]>("--root-path") { Arity = ArgumentArity.OneOrMore, Description = "Absolute AEF roots, paired with --root-id." };
        var source = new Option<string?>("--source-id") { Description = "Exact selected indexed source; never selects a latest run." };
        var instance = new Option<string?>("--expect-instance") { Description = "Required in indexed mode: exact inspected index instance." };
        var generation = new Option<long?>("--expect-generation") { Description = "Required in indexed mode: exact inspected index generation." };
        var subject = new Option<string?>("--subject") { Description = "Required in indexed mode: exact sealed subject reference." };
        var version = new Option<string?>("--version") { Description = "Required in indexed mode: exact sealed subject version." };
        var at = new Option<string?>("--at") { Description = "Required in indexed mode: explicit evidence view time. Recording does not advance it." };
        var catalogue = new Option<string?>("--catalogue") { Description = "Explicit absolute requirement catalogue; required for a configured requirement target." };
        var expectedCatalogue = new Option<string?>("--expect-catalogue") { Description = "Exact catalogue source digest, required whenever --catalogue is supplied." };
        foreach (var option in new Option[] { index, roots, paths, source, instance, generation, subject, version, at, catalogue, expectedCatalogue })
            command.Add(option);
        return parsed =>
        {
            var options = new IndexedSelection
            {
                Index = parsed.GetValue(index), RootIds = parsed.GetValue(roots) ?? [], RootPaths = parsed.GetValue(paths) ?? [],
                SourceId = parsed.GetValue(source), ExpectedInstance = parsed.GetValue(instance), ExpectedGeneration = parsed.GetValue(generation),
                Subject = parsed.GetValue(subject), Version = parsed.GetValue(version), At = parsed.GetValue(at),
                Catalogue = parsed.GetValue(catalogue), ExpectedCatalogue = parsed.GetValue(expectedCatalogue)
            };
            return options.RootIds.Length > 0 || options.RootPaths.Length > 0 ||
                options.ExpectedGeneration is not null || new[] { options.Index, options.SourceId, options.ExpectedInstance,
                    options.Subject, options.Version, options.At, options.Catalogue, options.ExpectedCatalogue }.Any(x => x is not null)
                ? options : null;
        };
    }

    private static ConfiguredDecision PreviewIndexed(IndexedSelection options, AefDecisionIntent intent, IAefDecisionJournal journal,
        TrustPolicy? policy, string? runHash, string? snapshot, string? policyDigest, CancellationToken token)
    {
        if (options.RootIds.Length is < 1 or > 256 || options.RootIds.Length != options.RootPaths.Length ||
            string.IsNullOrWhiteSpace(options.ExpectedInstance) || options.ExpectedInstance.Length > 256 ||
            options.ExpectedGeneration is null or < 0 || !Hash(runHash) || !Hash(snapshot) || !Hash(policyDigest) ||
            !Hash(options.SourceId) || string.IsNullOrWhiteSpace(options.Subject) || string.IsNullOrWhiteSpace(options.Version) ||
            options.At is null || (options.Catalogue is null) != (options.ExpectedCatalogue is null) ||
            options.ExpectedCatalogue is not null && !Hash(options.ExpectedCatalogue))
            throw new ArgumentException("Indexed decisions require the complete inspected source and authority binding.");
        var index = Absolute(options.Index);
        var roots = options.RootIds.Select((id, i) => new EvidenceIndexRoot(id, Absolute(options.RootPaths[i]), IndexedEvidenceKind.Aef)).ToArray();
        try { _ = new EvidenceIndexRootPlanner().Plan(roots, cancellationToken: token); }
        catch (EvidenceIndexException) { throw new IndexedRefusal(QueryState.InvalidRequest, "invalid-decision-roots"); }
        if (policyDigest != RequirementEvidenceReader.PolicyDigest(policy))
            throw new IndexedRefusal(QueryState.StaleCursor, "decision-authority-changed");
        var catalogue = options.Catalogue is null ? null : RequirementCatalogueFile.Read(Absolute(options.Catalogue));
        if (options.ExpectedCatalogue != catalogue?.Digest)
            throw new IndexedRefusal(QueryState.StaleCursor, "decision-authority-changed");
        IDecisionCommandService service = new DecisionCommandService(new SqliteEvidenceSourceLookup(new() { DatabasePath = index }),
            new SuiteIdentityReader(), journal, roots, catalogue);
        var selection = new DecisionSourceSelection(options.SourceId!, new(options.ExpectedInstance, options.ExpectedGeneration.Value, runHash!),
            new(options.Subject, options.Version), AefTime.Parse(options.At));
        var ticket = Require(service.Preview(new(selection, snapshot!, intent), token));
        return new(service, ticket, catalogue?.Digest);
    }

    private static T Require<T>(QueryResult<T> outcome) where T : class => outcome.Data is { } data && outcome.State == QueryState.Available
        ? data : throw new IndexedRefusal(outcome.State, outcome.Code ?? "decision-unavailable");

    private static void WriteReport(TextWriter output, object report, ConfiguredDecision? configured, bool? sourceStillCurrent = null)
    {
        var document = JsonSerializer.SerializeToNode(report)!.AsObject();
        if (configured is not null)
        {
            var selection = configured.Ticket.Selection;
            document["selection"] = JsonSerializer.SerializeToNode(new
            {
                selection.SourceId, selection.Binding.IndexInstanceId, selection.Binding.IndexGeneration, selection.Binding.RunHash,
                subject = selection.Subject.Ref, version = selection.Subject.Version, at = selection.At.ToString(),
                catalogueDigest = configured.CatalogueDigest, scope = configured.Ticket.Preview.Scope
            }, EvidenceCommand.Json);
            if (sourceStillCurrent is { } current) document["sourceStillCurrent"] = current;
        }
        output.WriteLine(document.ToJsonString());
    }

    private static string Absolute(string? path) => path is not null && Path.IsPathFullyQualified(path)
        ? Path.GetFullPath(path) : throw new ArgumentException("An absolute configured path is required.");
    private static bool Hash(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigitLower);
    private sealed class IndexedRefusal(QueryState state, string code) : Exception
    {
        internal QueryState State { get; } = state;
        internal string Code { get; } = code;
    }
}

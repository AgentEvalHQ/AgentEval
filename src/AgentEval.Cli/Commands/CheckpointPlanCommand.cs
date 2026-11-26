// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Indexing;
using AgentEval.MissionControl.Core;
using AgentEval.Results.Json;
using AgentEval.Results.Requirements;

namespace AgentEval.Cli.Commands;

/// <summary>Actual shared checkpoint producer and immutable local draft commands. No Runner or provider invocation.</summary>
internal static class CheckpointPlanCommand
{
    // Like Runner dry-run, read-only planning must bypass the global diagnostic file writers.
    internal static bool IsReadOnlyInvocation(ParseResult parsed, RootCommand root) =>
        root.Subcommands.Single(c => c.Name == "checkpoint-plan").Subcommands.Any(c =>
            ReferenceEquals(c, parsed.CommandResult.Command) && c.Name is "preview" or "open");

    internal static Command Create()
    {
        var group = new Command("checkpoint-plan", "Preview, save or reopen exact workspace-owned checkpoint plans; never approve spend or execute an agent.");
        foreach (var verb in new[] { "preview", "save", "open" })
        {
            var command = new Command(verb, "Use the configured shared checkpoint planning service.");
            var config = new Option<string?>("--config"); var request = new Option<string?>("--request-json");
            var authority = new Option<string?>("--expect-authority"); var fingerprint = new Option<string?>("--expect-fingerprint");
            var id = new Option<string?>("--checkpoint-id"); var template = new Option<string?>("--template-json"); var templateFile = new Option<string?>("--template-file");
            var guardFile = new Option<string?>("--authority-file"); var guardHash = new Option<string?>("--expect-authority-file");
            var arguments = new Option<string?>("--arguments-file"); var json = new Option<bool>("--json");
            foreach (var option in new Option[] { config, request, authority, fingerprint, id, template, templateFile, guardFile, guardHash, arguments, json }) command.Add(option);
            command.SetAction((ParseResult parsed, CancellationToken token) =>
            {
                if (parsed.GetValue(arguments) is { } file)
                {
                    try
                    {
                        if (parsed.CommandResult.Children.OfType<OptionResult>().Any(o => !o.Implicit && o.Option != arguments && o.Option != json))
                            return Task.FromResult(Emit(Console.Out, QueryState.InvalidRequest, "invalid-arguments-file"));
                        parsed = command.Parse(EvidenceCommand.ReadArgumentsFile(file));
                        if (parsed.Errors.Count > 0 || parsed.CommandResult.Command != command) return Task.FromResult(Emit(Console.Out, QueryState.InvalidRequest, "invalid-arguments-file"));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or AefReadException or ArgumentException or InvalidOperationException)
                    { return Task.FromResult(Emit(Console.Out, QueryState.InvalidRequest, "invalid-arguments-file")); }
                }
                return Task.FromResult(Run(verb, parsed.GetValue(config), parsed.GetValue(request), parsed.GetValue(authority),
                    parsed.GetValue(fingerprint), parsed.GetValue(id), parsed.GetValue(template), parsed.GetValue(guardFile), parsed.GetValue(guardHash), Console.Out, token, parsed.GetValue(templateFile)));
            });
            group.Add(command);
        }
        return group;
    }

    internal static int Run(string verb, string? configurationPath, string? requestJson, string? expectedAuthority,
        string? expectedFingerprint, string? checkpointId, string? templateJson, string? authorityFile, string? expectedAuthorityFile,
        TextWriter output, CancellationToken token = default, string? templateFile = null)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (configurationPath is null || !Path.IsPathFullyQualified(configurationPath) ||
                verb is not ("preview" or "save" or "open") || (authorityFile is null) != (expectedAuthorityFile is null) ||
                verb == "open" && (requestJson is not null || templateJson is not null || templateFile is not null || checkpointId is null) ||
                templateJson is not null && templateFile is not null || templateFile is not null && !Path.IsPathFullyQualified(templateFile) ||
                verb != "open" && (requestJson is null || checkpointId is not null) || verb == "save" && (expectedFingerprint is null || expectedAuthority is null))
                return Emit(output, QueryState.InvalidRequest, "invalid-planning-command");
            var request = requestJson is null ? null : CheckpointPlanningRequestJson.Read(Encoding.UTF8.GetBytes(requestJson));
            var templateBytes = templateFile is not null ? RequirementCatalogueFile.ReadBytes(templateFile) : templateJson is null ? null : Encoding.UTF8.GetBytes(templateJson);
            IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? overrides = templateBytes is null ? null :
                new Dictionary<string, ReadOnlyMemory<byte>> { [request!.TemplateId] = templateBytes };
            void Guard(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (templateFile is not null && Hash(RequirementCatalogueFile.ReadBytes(templateFile)) != Hash(templateBytes!))
                    throw new EvidenceIndexException("planning-template-file-changed");
                if (authorityFile is not null && (!Path.IsPathFullyQualified(authorityFile) || Hash(RequirementCatalogueFile.ReadBytes(authorityFile)) != expectedAuthorityFile))
                    throw new EvidenceIndexException("planning-host-authority-changed");
            }
            var configuration = CheckpointPlanningConfiguration.Load(configurationPath, overrides, Guard);
            if (expectedAuthority is not null && configuration.AuthorityDigest != expectedAuthority) return Emit(output, QueryState.StaleCursor, "planning-authority-changed");
            if (verb == "open")
            {
                var opened = configuration.Service.Open(checkpointId!, expectedFingerprint, token);
                return opened.Data is null ? Emit(output, opened.State, opened.Code) : Emit(output, opened.State, null, Data(configuration, opened.Data));
            }
            var proposed = configuration.Service.Preview(request!, token);
            if (proposed.Data is not { } preview) return Emit(output, proposed.State, proposed.Code);
            if (expectedFingerprint is not null && expectedFingerprint != preview.Bundle.Fingerprint) return Emit(output, QueryState.StaleCursor, "planning-preview-changed");
            if (verb == "preview") return Emit(output, proposed.State, null, Data(configuration, preview.Bundle));
            var saved = configuration.Service.Save(preview, token);
            return saved.Data is null ? Emit(output, saved.State, saved.Code) : Emit(output, saved.State, null,
                new { authorityDigest = configuration.AuthorityDigest, saved.Data.Receipt, saved.Data.ContextStillCurrent });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return Emit(output, QueryState.Unavailable, "planning-cancelled-before-known-publication"); }
        catch (EvidenceIndexException error) { return Emit(output, error.Code.Contains("changed", StringComparison.Ordinal) ? QueryState.StaleCursor : QueryState.Unavailable, error.Code); }
        catch (Exception error) when (error is FormatException or ArgumentException or AefReadException) { return Emit(output, QueryState.InvalidRequest, "invalid-planning-configuration-or-request"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Emit(output, QueryState.Unavailable, "planning-input-or-store-unavailable"); }
    }

    private static object Data(CheckpointPlanningConfiguration configuration, CheckpointPlanningBundle bundle) => new
    {
        authorityDigest = configuration.AuthorityDigest, bundle.CheckpointId, bundle.Fingerprint,
        files = bundle.Files().ToDictionary(p => p.Key, p => new { sha256 = Hash(p.Value), utf8 = Encoding.UTF8.GetString(p.Value) }, StringComparer.Ordinal)
    };
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static int Emit(TextWriter output, QueryState state, string? code, object? data = null)
    {
        var text = JsonSerializer.Serialize(new { state, code, data }, EvidenceCommand.Json);
        if (Encoding.UTF8.GetByteCount(text) > 32 << 20) { state = QueryState.ResourceLimit; text = JsonSerializer.Serialize(new { state, code = "planning-output-limit", data = (object?)null }, EvidenceCommand.Json); }
        output.WriteLine(text);
        return state == QueryState.Available ? ExitCodes.Success : state is QueryState.InvalidRequest or QueryState.ResourceLimit or QueryState.NotConfigured ? ExitCodes.UsageError : ExitCodes.RuntimeError;
    }
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Cli;
using AgentEval.Cli.Commands;
using AgentEval.Indexing;
using AgentEval.MissionControl.Core;
using AgentEval.Results;
using AgentEval.Results.Checkpoints;

namespace AgentEval.Tests.Cli;

public sealed partial class EvidenceCommandTests
{
    private static readonly string PlanningRecipe = """
        {"schemaVersion":"1.0","ref":"template:generated-cli","version":"1",
         "description":"GENERATED protocol configuration; no provider evidence",
         "lanes":[{"lane":"quality","rule":{"kind":"evidence-present","runs":1},"runs":[],"blocking":true}],
         "ruleSources":{"quality":{"ref":"policy:generated-cli","version":"1"}},
         "suites":[{"ref":"suite:generated-cli","version":"1","lane":"quality"}],
         "execution":{"contentCapture":"off","targetMode":"live","isolation":"process","provider":"local"},
         "limits":{"maxUsd":1,"cases":2,"timeout":"PT90S"}}
        """;
    private string PlanningConfig()
    {
        WriteRun("planning-seed"); var template = Path.Combine(_temporary, "planning-template.json"); File.WriteAllText(template, PlanningRecipe);
        var path = Path.Combine(_temporary, "planning.json"); File.WriteAllText(path, new JsonObject
        {
            ["schemaVersion"] = "1.0", ["workspaceId"] = "workspace:generated-cli", ["index"] = Database, ["store"] = Path.Combine(_temporary, "plans"),
            ["roots"] = new JsonArray(new JsonObject { ["id"] = Root.RootId, ["path"] = Root.Directory }),
            ["templates"] = new JsonArray(new JsonObject { ["id"] = "release", ["path"] = template })
        }.ToJsonString()); return path;
    }
    private static string PlanningIntent() => Encoding.UTF8.GetString(CheckpointPlanningRequestJson.Write(new("release", "agent:query", "git:exact",
        "checkpoint:generated-cli", "plan:generated-cli", AefTime.Parse(At), [])));
    private static (int Exit, JsonNode Json) PlanRun(string config, string verb = "preview", string? request = null, string? authority = null,
        string? fingerprint = null, string? id = null, string? template = null, string? guardFile = null, string? guardHash = null)
    {
        using var output = new StringWriter(); var code = CheckpointPlanCommand.Run(verb, config, verb == "open" ? null : request ?? PlanningIntent(),
            authority, fingerprint, id, template, guardFile, guardHash, output); return (code, JsonNode.Parse(output.ToString())!);
    }

    [Fact]
    public void PlanningCli_ActualSharedProducer_ReturnsExactOriginalCanonicalBytesWithoutPersistence()
    {
        var path = PlanningConfig(); var config = CheckpointPlanningConfiguration.Load(path);
        var direct = config.Service.Preview(CheckpointPlanningRequestJson.Read(Encoding.UTF8.GetBytes(PlanningIntent()))).Data!;
        var actual = PlanRun(path); Assert.Equal(ExitCodes.Success, actual.Exit); Assert.Equal("available", (string?)actual.Json["state"]);
        Assert.Equal(direct.Bundle.Fingerprint, (string?)actual.Json["data"]!["fingerprint"]);
        Assert.Equal(direct.AuthorityDigest, (string?)actual.Json["data"]!["authorityDigest"]);
        foreach (var file in direct.Bundle.Files())
        {
            var wire = actual.Json["data"]!["files"]![file.Key]!;
            Assert.Equal(file.Value, Encoding.UTF8.GetBytes((string)wire["utf8"]!));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(file.Value)).ToLowerInvariant(), (string?)wire["sha256"]);
        }
        Assert.False(Directory.Exists(config.StorePath)); Assert.DoesNotContain(_temporary, actual.Json.ToJsonString());
    }

    [Fact]
    public void PlanningCli_SaveRequiresExactReviewedAuthorityAndFingerprint_ThenOpenReturnsTheSameBytes()
    {
        var path = PlanningConfig(); var proposed = PlanRun(path).Json["data"]!; var authority = (string)proposed["authorityDigest"]!; var fingerprint = (string)proposed["fingerprint"]!;
        Assert.Equal(ExitCodes.UsageError, PlanRun(path, "save").Exit);
        Assert.NotEqual(ExitCodes.Success, PlanRun(path, "save", authority: authority, fingerprint: new string('0', 64)).Exit);
        Assert.False(Directory.Exists(Path.Combine(_temporary, "plans")));
        var saved = PlanRun(path, "save", authority: authority, fingerprint: fingerprint); Assert.Equal(ExitCodes.Success, saved.Exit);
        Assert.True((bool)saved.Json["data"]!["contextStillCurrent"]!);
        var opened = PlanRun(path, "open", fingerprint: fingerprint, id: "checkpoint:generated-cli"); Assert.Equal(ExitCodes.Success, opened.Exit);
        Assert.True(JsonNode.DeepEquals(proposed["files"], opened.Json["data"]!["files"]));
        Assert.NotEqual(ExitCodes.Success, PlanRun(path, "save", authority: authority, fingerprint: fingerprint).Exit);
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("template")]
    [InlineData("index")]
    [InlineData("host")]
    public void PlanningCli_ChangedAuthority_RefusesBeforePublishingAnyDraft(string changed)
    {
        var path = PlanningConfig(); var proposed = PlanRun(path).Json["data"]!; var host = Path.Combine(_temporary, "host.json"); File.WriteAllText(host, "GENERATED ORIGINAL HOST");
        var hostHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(host))).ToLowerInvariant();
        if (changed == "configuration") File.AppendAllText(path, " ");
        if (changed == "template") File.AppendAllText(Path.Combine(_temporary, "planning-template.json"), " ");
        if (changed == "index") WriteRun("new-index-source");
        if (changed == "host") File.AppendAllText(host, " CHANGED");
        var result = PlanRun(path, "save", authority: (string)proposed["authorityDigest"]!, fingerprint: (string)proposed["fingerprint"]!, guardFile: host, guardHash: hostHash);
        Assert.NotEqual(ExitCodes.Success, result.Exit); Assert.Null(result.Json["data"]); Assert.False(Directory.Exists(Path.Combine(_temporary, "plans")));
    }

    [Fact]
    public void PlanningCli_NewVersionedTemplate_IsSharedWithTheSameProducerAndOriginalVersionCannotBeEdited()
    {
        var path = PlanningConfig(); var template = JsonNode.Parse(PlanningRecipe)!; template["lanes"]![0]!["blocking"] = false;
        Assert.Equal(ExitCodes.UsageError, PlanRun(path, template: template.ToJsonString()).Exit);
        template["version"] = "2"; var result = PlanRun(path, template: template.ToJsonString()); Assert.Equal(ExitCodes.Success, result.Exit);
        var checkpoint = JsonNode.Parse((string)result.Json["data"]!["files"]!["checkpoint.json"]!["utf8"]!)!;
        Assert.Equal("2", (string?)checkpoint["template"]!["version"]); Assert.False((bool)checkpoint["lanes"]![0]!["blocking"]!);
        Assert.Equal(PlanningRecipe, File.ReadAllText(Path.Combine(_temporary, "planning-template.json")));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("too-many")]
    [InlineData("latest")]
    public void PlanningCli_InvalidRequest_DoesNotInferPolicyOrVersion(string scenario)
    {
        var path = PlanningConfig(); var request = JsonNode.Parse(PlanningIntent())!;
        if (scenario == "unknown") request["guess"] = true;
        if (scenario == "latest") request["requestedVersion"] = "latest";
        if (scenario == "too-many") for (var i = 0; i < 9; i++) request["evidence"]!.AsArray().Add(new JsonObject());
        var result = PlanRun(path, request: request.ToJsonString()); Assert.Equal(ExitCodes.UsageError, result.Exit);
        Assert.Null(result.Json["data"]); Assert.False(Directory.Exists(Path.Combine(_temporary, "plans")));
    }

    [Fact]
    public void PlanningCli_CommandTree_PreservesExactArgumentsForAllThreeWorkingVerbs()
    {
        var path = PlanningConfig();
        foreach (var verb in new[] { "preview", "save", "open" })
        {
            var parsed = CliCommandTree.Build().Root.Parse(["checkpoint-plan", verb, "--config=" + path, "--request-json=" + PlanningIntent(), "--json"]);
            Assert.Empty(parsed.Errors); Assert.Equal(verb, parsed.CommandResult.Command.Name);
        }
    }

    [Fact]
    public void PlanningCli_ExplicitLargeTemplateFile_PreservesOriginalBytesWithoutAShellLengthLimit()
    {
        var path = PlanningConfig(); var recipe = JsonNode.Parse(PlanningRecipe)!; recipe["version"] = "2";
        recipe["description"] = new string('x', 4000);
        // Whitespace belongs to the exact source identity and can legitimately exceed an inline command limit.
        var bytes = Encoding.UTF8.GetBytes(recipe.ToJsonString() + new string(' ', 40000)); var templateFile = Path.Combine(_temporary, "large-template.json");
        File.WriteAllBytes(templateFile, bytes); using var output = new StringWriter();
        var code = CheckpointPlanCommand.Run("preview", path, PlanningIntent(), null, null, null, null, null, null, output, templateFile: templateFile);
        Assert.Equal(ExitCodes.Success, code); var result = JsonNode.Parse(output.ToString())!;
        Assert.Equal(bytes, Encoding.UTF8.GetBytes((string)result["data"]!["files"]!["template.json"]!["utf8"]!));
        Assert.False(Directory.Exists(Path.Combine(_temporary, "plans")));
    }

    [Fact]
    public void PlanningCli_ReadOnlyEntryPoints_BypassGlobalDiagnosticWritersAndNeverTreatSaveAsPure()
    {
        var tree = CliCommandTree.Build();
        foreach (var verb in new[] { "preview", "open", "save" })
        {
            var parsed = tree.Root.Parse(["checkpoint-plan", verb, "--config=generated.json"]);
            Assert.Equal(verb != "save", CheckpointPlanCommand.IsReadOnlyInvocation(parsed, tree.Root));
        }
    }
}

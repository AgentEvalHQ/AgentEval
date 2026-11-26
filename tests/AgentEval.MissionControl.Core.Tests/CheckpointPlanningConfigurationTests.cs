// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Indexing;

namespace AgentEval.MissionControl.Core.Tests;

public sealed partial class SuiteQueryServiceTests
{
    private string PlanningConfiguration()
    {
        var template = Path.Combine(_root, "template.json"); File.WriteAllBytes(template, PlanningTemplate().ToBytes());
        var config = Path.Combine(_root, "planning.json");
        File.WriteAllText(config, new JsonObject
        {
            ["schemaVersion"] = "1.0", ["workspaceId"] = "workspace:generated", ["index"] = Options.DatabasePath,
            ["store"] = Path.Combine(_root, "plans"), ["roots"] = new JsonArray(new JsonObject { ["id"] = Root.RootId, ["path"] = Root.Directory }),
            ["templates"] = new JsonArray(new JsonObject { ["id"] = "release", ["path"] = template })
        }.ToJsonString());
        return config;
    }

    [Fact]
    public void PlanningConfiguration_ExplicitFiles_AreReadWithoutCreatingStoreAndRequestsRoundTripExactly()
    {
        using var writer = Writer(); writer.BindRoots([Root]); var config = CheckpointPlanningConfiguration.Load(PlanningConfiguration());
        Assert.False(Directory.Exists(config.StorePath)); Assert.Equal("1", Assert.Single(config.Templates).Version);
        var request = PlanningRequest(); var bytes = CheckpointPlanningRequestJson.Write(request); var roundTrip = CheckpointPlanningRequestJson.Read(bytes);
        Assert.Equal(bytes, CheckpointPlanningRequestJson.Write(roundTrip)); Assert.Equal(PlanningAt, roundTrip.At);
        Assert.Equal(QueryState.Available, config.Service.Preview(roundTrip).State);
        Assert.False(Directory.Exists(config.StorePath));
    }

    [Theory]
    [InlineData("template")]
    [InlineData("configuration")]
    [InlineData("index")]
    public void PlanningConfiguration_ChangedInputsEvenWithoutSelectedEvidence_InvalidatePreview(string input)
    {
        using var writer = Writer(); writer.BindRoots([Root]); var path = PlanningConfiguration(); var config = CheckpointPlanningConfiguration.Load(path);
        var preview = config.Service.Preview(PlanningRequest()).Data!;
        if (input == "index") WriteDefinition(writer, "changed-index", true, false);
        else File.AppendAllText(input == "template" ? Path.Combine(_root, "template.json") : path, " ");
        Assert.Throws<EvidenceIndexException>(() => config.Recheck());
        Assert.Equal(QueryState.StaleCursor, config.Service.Save(preview).State); Assert.False(Directory.Exists(config.StorePath));
    }

    [Fact]
    public void PlanningConfiguration_VersionedInMemoryEdit_PersistsExactTemplateWithoutEditingOriginal()
    {
        using var writer = Writer(); writer.BindRoots([Root]); var path = PlanningConfiguration(); var original = File.ReadAllBytes(Path.Combine(_root, "template.json"));
        var template = PlanningTemplate().ToJson(); template["version"] = "2"; template["lanes"]![0]!["blocking"] = false;
        var edited = Encoding.UTF8.GetBytes(template.ToJsonString());
        var config = CheckpointPlanningConfiguration.Load(path, new Dictionary<string, ReadOnlyMemory<byte>> { ["release"] = edited });
        var preview = config.Service.Preview(PlanningRequest()).Data!; var saved = config.Service.Save(preview);
        Assert.Equal(QueryState.Available, saved.State); var reopened = config.Service.Open(preview.Bundle.CheckpointId).Data!;
        Assert.Equal(edited, reopened.Files()["template.json"]); Assert.Equal(original, File.ReadAllBytes(Path.Combine(_root, "template.json")));
        Assert.Equal("2", (string?)reopened.Checkpoint()["template"]!["version"]); Assert.False((bool)reopened.Checkpoint()["lanes"]![0]!["blocking"]!);
    }

    [Fact]
    public void PlanningConfiguration_SameVersionEditOrOverlappingStore_RefusesBeforeAnyWrite()
    {
        using var writer = Writer(); writer.BindRoots([Root]); var path = PlanningConfiguration(); var template = PlanningTemplate().ToJson(); template["lanes"]![0]!["blocking"] = false;
        Assert.Throws<FormatException>(() => CheckpointPlanningConfiguration.Load(path,
            new Dictionary<string, ReadOnlyMemory<byte>> { ["release"] = Encoding.UTF8.GetBytes(template.ToJsonString()) }));
        var config = JsonNode.Parse(File.ReadAllText(path))!; config["store"] = Root.Directory; File.WriteAllText(path, config.ToJsonString());
        Assert.Throws<IOException>(() => CheckpointPlanningConfiguration.Load(path)); Assert.Empty(Directory.GetFileSystemEntries(Root.Directory));
    }

    [Theory]
    [InlineData("request")]
    [InlineData("selection")]
    [InlineData("configuration")]
    public void PlanningConfiguration_UnknownClosedMembers_RefuseWithStructuredGuidance(string kind)
    {
        using var writer = Writer(); writer.BindRoots([Root]); var path = PlanningConfiguration();
        if (kind == "configuration")
        {
            var document = JsonNode.Parse(File.ReadAllText(path))!; document["apiKey"] = "GENERATED-DO-NOT-USE"; File.WriteAllText(path, document.ToJsonString());
            Assert.Throws<FormatException>(() => CheckpointPlanningConfiguration.Load(path));
        }
        else
        {
            var request = JsonNode.Parse(CheckpointPlanningRequestJson.Write(PlanningRequest()))!;
            if (kind == "request") request["guessLatest"] = true;
            else request["evidence"]!.AsArray().Add(new JsonObject { ["unboundedSource"] = "GENERATED" });
            var error = Assert.Throws<FormatException>(() => CheckpointPlanningRequestJson.Read(Encoding.UTF8.GetBytes(request.ToJsonString())));
            Assert.Contains("Expected:", error.Message); Assert.Contains("Suggestions:", error.Message);
        }
    }
}

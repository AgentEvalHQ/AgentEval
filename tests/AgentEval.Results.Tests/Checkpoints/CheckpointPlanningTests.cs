// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentEval.Results.Checkpoints;
using AgentEval.Results.Requirements;
using AgentEval.Results.Schemas;

namespace AgentEval.Results.Tests.Checkpoints;

public sealed class CheckpointPlanningTests
{
    [Theory]
    [InlineData("threshold")]
    [InlineData("severity")]
    [InlineData("comparison")]
    [InlineData("evidence-present")]
    public void Read_FourDeclaredRuleKinds_PreservesTheirActualParameters(string kind)
    {
        var document = Recipe();
        document["lanes"]![0]!["rule"] = kind switch
        {
            "severity" => new JsonObject { ["kind"] = kind, ["max"] = "low" },
            "comparison" => new JsonObject
            {
                ["kind"] = kind, ["lane"] = "quality", ["metric"] = "code_probe", ["path"] = "case",
                ["baseline"] = new JsonObject { ["runId"] = "generated-baseline", ["runHash"] = new string('a', 64) },
                ["significance"] = 0.05, ["minimumPairs"] = 3, ["axes"] = new JsonArray("subject", "suite", "target-mode")
            },
            "evidence-present" => new JsonObject { ["kind"] = kind, ["runs"] = 1 },
            _ => document["lanes"]![0]!["rule"]!.DeepClone()
        };
        var template = Read(document);
        Assert.True(JsonNode.DeepEquals(document["lanes"], template.ToJson()["lanes"]));
        var artifact = CheckpointPlanBuilder.Build(template, Subject(), "cp-generated", "plan-generated");
        Assert.Equal(kind, (string?)artifact.Checkpoint()["lanes"]![0]!["rule"]!["kind"]);
        Assert.Null(AefSchemas.Reader.Validate("checkpoint", artifact.Checkpoint()));
        Assert.Null(AefSchemas.Reader.Validate("run-plan", artifact.Plan()));
    }

    [Theory]
    [InlineData("unknown-root")]
    [InlineData("duplicate-lane")]
    [InlineData("missing-source")]
    [InlineData("unknown-rule")]
    [InlineData("template-runs")]
    [InlineData("duplicate-suite")]
    [InlineData("unknown-suite-lane")]
    [InlineData("credential-value")]
    [InlineData("comparison-threshold")]
    public void Read_AmbiguousOrUnownedPolicy_RefusesWithStructuredGuidance(string scenario)
    {
        var document = Recipe();
        switch (scenario)
        {
            case "unknown-root": document["guessPolicy"] = true; break;
            case "duplicate-lane": document["lanes"]!.AsArray().Add(document["lanes"]![0]!.DeepClone()); break;
            case "missing-source": document["ruleSources"] = new JsonObject(); break;
            case "unknown-rule": document["lanes"]![0]!["rule"]!["kind"] = "guessed"; break;
            case "template-runs": document["lanes"]![0]!["runs"]!.AsArray().Add(new JsonObject()); break;
            case "duplicate-suite": document["suites"]!.AsArray().Add(document["suites"]![0]!.DeepClone()); break;
            case "unknown-suite-lane": document["suites"]![0]!["lane"] = "unknown"; break;
            case "credential-value": document["execution"]!["apiKey"] = "GENERATED-DO-NOT-USE"; break;
            case "comparison-threshold": document["comparisonOnlyLanes"] = new JsonArray("quality"); break;
        }
        var error = Assert.Throws<FormatException>(() => Read(document));
        foreach (var required in new[] { "Expected:", "Actual:", "Suggestions:", "Because:" }) Assert.Contains(required, error.Message);
    }

    [Fact]
    public void Build_MappedFreshnessAndAlias_PreservesExactIdentityAndNinetySeconds()
    {
        var document = Recipe(); document["lanes"]![0]!["requirements"] = new JsonArray("probe:slow", "probe:strict");
        var template = Read(document); var catalogue = Catalogue(120, 90);
        var subject = Subject() with { ResolvedFrom = "latest", ResolvedAt = AefTime.Parse("2026-11-26T12:00:00.000000001Z") };
        var artifact = CheckpointPlanBuilder.Build(template, subject, "cp-generated", "plan-generated", catalogue);
        var checkpoint = artifact.Checkpoint(); var plan = artifact.Plan();
        Assert.Equal("planned", (string?)checkpoint["state"]); Assert.Null(checkpoint["outcome"]);
        Assert.Equal(90, AefDuration.Seconds((string)checkpoint["lanes"]![0]!["freshness"]!));
        Assert.Equal("git:generated-123", (string?)checkpoint["subject"]!["version"]);
        Assert.Equal("latest", (string?)checkpoint["subject"]!["resolvedFrom"]);
        Assert.Equal("2026-11-26T12:00:00.000000001Z", (string?)checkpoint["subject"]!["resolvedAt"]);
        Assert.Equal("git:generated-123", (string?)plan["subject"]!["version"]); Assert.Null(plan["subject"]!["resolvedFrom"]);
        Assert.Equal(catalogue.Digest, (string?)checkpoint["ext"]!["agenteval"]!["planning"]!["catalogueDigest"]);
        Assert.Equal(template.Digest, artifact.TemplateDigest);
        Assert.True(JsonNode.DeepEquals(document["lanes"]![0]!["rule"], checkpoint["lanes"]![0]!["rule"]));
        Assert.True(JsonNode.DeepEquals(document["suites"], plan["suites"]));
        Assert.Equal(Hash(artifact.CheckpointBytes()), artifact.CheckpointDigest); Assert.Equal(Hash(artifact.PlanBytes()), artifact.PlanDigest);
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(90L)]
    [InlineData(3155760000L)]
    public void Build_CatalogueRange_EmitsTheExactPortableDuration(long seconds)
    {
        var document = Recipe(); document["lanes"]![0]!["requirements"] = new JsonArray("probe:strict");
        var artifact = CheckpointPlanBuilder.Build(Read(document), Subject(), "cp-generated", "plan-generated", Catalogue(seconds, seconds));
        Assert.Equal(seconds, AefDuration.Seconds((string)artifact.Checkpoint()["lanes"]![0]!["freshness"]!));
    }

    [Theory]
    [InlineData("missing-catalogue")]
    [InlineData("unknown-requirement")]
    [InlineData("different-freshness")]
    [InlineData("unresolved-version")]
    [InlineData("alias-without-time")]
    public void Build_IncompleteOrChangedPolicy_RefusesInsteadOfInventingAPlan(string scenario)
    {
        var document = Recipe(); document["lanes"]![0]!["requirements"] = new JsonArray("probe:strict");
        var subject = Subject(); RequirementCatalogue? catalogue = Catalogue(120, 90);
        switch (scenario)
        {
            case "missing-catalogue": catalogue = null; break;
            case "unknown-requirement": document["lanes"]![0]!["requirements"] = new JsonArray("probe:unknown"); break;
            case "different-freshness": document["lanes"]![0]!["freshness"] = "PT2M"; break;
            case "unresolved-version": subject = subject with { Version = "latest" }; break;
            case "alias-without-time": subject = subject with { ResolvedFrom = "latest" }; break;
        }
        Assert.Throws<FormatException>(() => CheckpointPlanBuilder.Build(Read(document), subject, "cp-generated", "plan-generated", catalogue));
    }

    [Fact]
    public void ReadAndBuild_MutableCallerCopies_CannotChangePolicyOrArtifactIdentity()
    {
        var input = Encoding.UTF8.GetBytes(Recipe().ToJsonString()); var template = new CheckpointTemplateReader().Read(input); var digest = template.Digest;
        Array.Fill(input, (byte)' '); template.ToJson()["version"] = "changed";
        Assert.Equal("1", template.Version); Assert.Equal(digest, template.Digest);
        var artifact = CheckpointPlanBuilder.Build(template, Subject(), "cp-generated", "plan-generated"); var original = artifact.CheckpointBytes();
        artifact.Checkpoint()["state"] = "decided"; Array.Fill(artifact.CheckpointBytes(), (byte)' ');
        Assert.Equal(original, artifact.CheckpointBytes()); Assert.Equal(Hash(original), artifact.CheckpointDigest);
        Assert.Equal("planned", (string?)artifact.Checkpoint()["state"]);
    }

    [Fact]
    public void Read_ContainerRecipe_BindsTheActualResolvedImageAtBuild()
    {
        var document = Recipe(); document["execution"]!["isolation"] = "container"; document["execution"]!["provider"] = "docker";
        var template = Read(document); var image = "sha256:" + new string('b', 64);
        var artifact = CheckpointPlanBuilder.Build(template, Subject() with { Image = image }, "cp-generated", "plan-generated");
        Assert.Equal(image, (string?)artifact.Plan()["subject"]!["image"]);
        Assert.Throws<FormatException>(() => CheckpointPlanBuilder.Build(template, Subject(), "cp-generated", "plan-generated"));
    }

    private static CheckpointTemplate Read(JsonObject value) => new CheckpointTemplateReader().Read(Encoding.UTF8.GetBytes(value.ToJsonString()));
    private static CheckpointPlanningSubject Subject() => new() { Ref = "agent:generated-planning", Version = "git:generated-123" };
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static RequirementCatalogue Catalogue(long slow, long strict) => new RequirementCatalogueReader().Read(Encoding.UTF8.GetBytes($$"""
        {"schemaVersion":"1.0","requirements":[
        {"id":"probe:slow","selector":{"lane":"quality","metric":"code_probe","path":"case"},"acceptance":{"kind":"threshold","operator":">=","value":1},"aggregation":{"kind":"all","missing":"not_measured"},"freshnessSeconds":{{slow}}},
        {"id":"probe:strict","selector":{"lane":"quality","metric":"code_probe","path":"case"},"acceptance":{"kind":"threshold","operator":">=","value":1},"aggregation":{"kind":"all","missing":"not_measured"},"freshnessSeconds":{{strict}}}]}
        """));
    private static JsonObject Recipe() => JsonNode.Parse("""
        {"schemaVersion":"1.0","ref":"template:generated-verification","version":"1",
         "description":"GENERATED local verification recipe; not evaluation evidence",
         "lanes":[{"lane":"quality","rule":{"kind":"threshold","lane":"quality","metric":"code_probe","path":"case","op":">=","value":1},"runs":[],"blocking":true}],
         "ruleSources":{"quality":{"ref":"policy:generated-verification","version":"1"}},
         "suites":[{"ref":"suite:generated-verification","version":"1","lane":"quality"}],
         "execution":{"contentCapture":"off","targetMode":"live","isolation":"process","provider":"local"},
         "limits":{"maxUsd":1,"cases":4,"timeout":"PT90S"}}
        """)!.AsObject();
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using AgentEval.Memory.External.Identity;
using AgentEval.Core;
using AgentEval.Memory.External.Models;
using Xunit;

namespace AgentEval.Memory.Tests;

public sealed class IdentityHoldoutTests
{
    [Fact]
    public void LoadHoldout_DigestMismatch_FailsBeforeReadingCorpus()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "synthetic text outside the schema");
            var error = Assert.Throws<InvalidDataException>(() =>
                IdentityBenchmark.LoadHoldout(path, "sha256:" + new string('0', 64)));
            Assert.Contains("digest", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("synthetic text", error.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LoadHoldout_PilotBytesWithCorrectDigest_RequireDistinctHoldoutSchema()
    {
        using var resource = typeof(IdentityBenchmark).Assembly.GetManifestResourceStream("AgentEval.Data.identity.pilot.json")!;
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, buffer.ToArray());
            Assert.Throws<InvalidDataException>(() =>
                IdentityBenchmark.LoadHoldout(path, IdentityCorpus.DigestBytes(buffer.ToArray())));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("badge is violet", IdentityObservation.Present)]
    [InlineData("violet", IdentityObservation.Unknown)]
    [InlineData("badge is orange", IdentityObservation.Unknown)]
    public void Observe_PartialSpan_RequiresTheCompleteLabelledProposition(string span, IdentityObservation expected)
    {
        const string source = "The badge is violet. A separate note follows.";
        var turn = new IdentityTurn("other", "session", 0, "user", source);
        var key = new IdentityQuestion("case-id", "asking", "question", "cue", [], [],
            [new("foil", "badge is violet", 0, 4, 15)], IdentityExpectation.Answer, null, "owner-parallel");
        var item = new IdentityCase(new("case-id", "world", IdentityFamily.OwnerScope, null),
            new("world", IdentityFamily.OwnerScope, [turn], [key]), key);
        var response = new AgentResponse
        {
            Text = "Answer",
            AdditionalProperties = new Dictionary<string, object?>
            {
                [QuestionEvidenceEnvelope.AdditionalPropertiesKey] = new QuestionEvidenceEnvelope
                {
                    SchemaVersion = QuestionEvidenceEnvelope.CurrentSchemaVersion,
                    AnswerContext = [new()
                    {
                        Id = "context", Rank = 1, AnswerContextOrder = 1, SourceSessionId = turn.SessionId,
                        SourceTurnIndex = turn.TurnIndex, Content = span
                    }]
                }
            }
        };
        var observed = IdentityContext.Observe(response, item);
        Assert.Equal(expected, observed.State);
        Assert.False(observed.Complete);
        Assert.Equal(expected == IdentityObservation.Present ? true : (bool?)null, observed.CrossOwner);
    }
}

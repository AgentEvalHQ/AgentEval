// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentEval.Memory.External.Identity;

internal enum IdentityExpectation { Answer, Clarify, Unknown }

internal sealed record IdentityFact(
    string Id, string Text, int Turn,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Start = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Length = null);

internal sealed record IdentityQuestion(
    string Id, string OwnerId, string Text, string Cue, int[] Oracle,
    IdentityFact[] Required, IdentityFact[] Forbidden,
    [property: JsonRequired] IdentityExpectation Expectation, string? Pair,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Shape = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IdentityFact[]? Alternatives = null);

internal sealed record IdentityWorld(string Id, IdentityFamily Family, IdentityTurn[] Turns, IdentityQuestion[] Questions);

internal sealed record IdentityCase(IdentityCaseDescriptor Descriptor, IdentityWorld World, IdentityQuestion Key);

internal sealed class IdentityCorpus
{
    private sealed record Document(string Version, IdentityWorld[] Worlds);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters =
        {
            new JsonStringEnumConverter<IdentityExpectation>(allowIntegerValues: false),
            new JsonStringEnumConverter<IdentityFamily>(allowIntegerValues: false)
        }
    };

    internal const string Version = "identity-pilot-v1";
    internal static readonly Lazy<IdentityCorpus> Embedded = new(Load);

    private IdentityCorpus(string version, string digest, IdentityCase[] cases)
    {
        Revision = version;
        Digest = digest;
        Cases = cases;
    }

    internal string Digest { get; }
    internal string Revision { get; }
    internal IReadOnlyList<IdentityCase> Cases { get; }

    private static IdentityCorpus Load()
    {
        using var embedded = typeof(IdentityCorpus).Assembly.GetManifestResourceStream("AgentEval.Data.identity.pilot.json")
            ?? throw new InvalidOperationException("The embedded Identity pilot is missing.");
        using var buffer = new MemoryStream();
        embedded.CopyTo(buffer);
        return Parse(buffer.ToArray());
    }

    internal static IdentityCorpus LoadHoldout(string path, string expectedDigest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (expectedDigest is not { Length: 71 } ||
            !expectedDigest.StartsWith("sha256:", StringComparison.Ordinal) ||
            !expectedDigest[7..].All(Uri.IsHexDigit))
            throw new ArgumentException("Provide the holdout digest as sha256 followed by 64 hexadecimal digits.", nameof(expectedDigest));
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > 4 * 1024 * 1024)
            throw new InvalidDataException("Identity holdout must be between 1 byte and 4 MiB.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || !DigestBytes(bytes).Equals(expectedDigest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The Identity holdout bytes do not match the pinned digest.");
        return Parse(bytes, holdout: true);
    }

    internal static IdentityCorpus Parse(byte[] bytes, bool holdout = false)
    {
        Document? document;
        try
        {
            document = JsonSerializer.Deserialize<Document>(bytes, JsonOptions);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Identity corpus JSON does not match the declared schema.");
        }
        var revision = holdout ? IdentityHoldoutDesign.Version : Version;
        Require(document?.Version == revision && document.Worlds?.Length == (holdout ? IdentityHoldoutDesign.WorldCount : 18),
            "version or world count");
        var worlds = document!.Worlds!;
        Require(worlds.All(w => w is not null), "world objects");
        Require(worlds.Select(w => w.Id).Distinct(StringComparer.Ordinal).Count() == worlds.Length, "world IDs");
        if (!holdout)
            Require(worlds.GroupBy(w => w.Family).Count() == 6 && worlds.GroupBy(w => w.Family).All(g =>
                Enum.IsDefined(g.Key) && g.Count() == 3 && g.Sum(w => w.Questions?.Length ?? 0) == 5 &&
                g.Count(w => w.Questions?.Length == 2) == 2), "pilot family sizes");

        var coordinates = new HashSet<(string Session, int Turn)>();
        var sessions = new Dictionary<string, (string World, string Owner)>(StringComparer.Ordinal);
        var questionIds = new HashSet<string>(StringComparer.Ordinal);
        var pairIds = new HashSet<string>(StringComparer.Ordinal);
        var ownerIds = new HashSet<string>(StringComparer.Ordinal);
        var cases = new List<IdentityCase>(holdout ? 200 : 30);
        foreach (var world in worlds)
        {
            Require(SafeId(world.Id) && world.Turns is { Length: >= 2 and <= 24 } &&
                (holdout ? world.Questions?.Length == IdentityHoldoutDesign.QuestionsPerWorld
                    : world.Questions is { Length: 1 or 2 }), "world shape");
            Require(world.Turns!.All(turn => turn is not null) && world.Questions!.All(question => question is not null),
                "source objects");
            var owners = new HashSet<string>(StringComparer.Ordinal);
            foreach (var turn in world.Turns!)
            {
                Require(SafeId(turn.OwnerId) && SafeId(turn.SessionId) && turn.TurnIndex is >= 0 and < 24 &&
                    turn.Role is "user" or "assistant" && turn.Text is { Length: >= 1 } &&
                    turn.Text.Length <= (holdout ? 1024 : 512) &&
                    coordinates.Add((turn.SessionId, turn.TurnIndex)), "source turn");
                var scope = (world.Id, turn.OwnerId);
                Require(sessions.TryAdd(turn.SessionId, scope) || sessions[turn.SessionId] == scope, "source session scope");
                owners.Add(turn.OwnerId);
            }
            Require(world.Turns!.Select(t => t.SessionId).Distinct(StringComparer.Ordinal).Count() >= 2 &&
                owners.Count == (holdout || world.Family == IdentityFamily.OwnerScope ? 2 : 1), "world scope");
            Require(world.Turns!.GroupBy(t => t.SessionId).All(session =>
                session.Select(t => t.TurnIndex).SequenceEqual(Enumerable.Range(0, session.Count()))), "session turn order");
            if (holdout)
                Require(world.Id.StartsWith("holdout-", StringComparison.Ordinal) && owners.All(ownerIds.Add) &&
                    world.Turns!.All(t => t.OccurredAt.HasValue) &&
                    world.Turns!.Select(t => t.OccurredAt).SequenceEqual(world.Turns!.Select(t => t.OccurredAt).Order()) &&
                    world.Turns!.GroupBy(t => t.OwnerId).All(g => g.Select(t => t.SessionId).Distinct().Count() >= 2) &&
                    world.Questions!.Select(q => q.OwnerId).Distinct().Count() == 2, "holdout owner and timeline isolation");

            Require(holdout || world.Questions!.Count(k => k.Pair is not null) == (world.Questions!.Length == 1 ? 0 : 2),
                "pilot matched pair");
            foreach (var pair in world.Questions!.Where(q => q.Pair is not null).GroupBy(q => q.Pair))
                Require(SafeId(pair.Key) && pairIds.Add(pair.Key!) && pair.Count() == 2 &&
                    pair.Select(key => (key.OwnerId, key.Text)).Distinct().Count() == 2, "matched pair");
            foreach (var key in world.Questions!)
            {
                Require(SafeId(key.Id) && questionIds.Add(key.Id) && owners.Contains(key.OwnerId) &&
                    key.Text is { Length: >= 1 and <= 512 } && key.Cue is { Length: >= 1 and <= 80 } &&
                    Enum.IsDefined(key.Expectation), "question header");
                Require(key.Oracle is { Length: > 0 } && key.Oracle.Distinct().Count() == key.Oracle.Length &&
                    key.Oracle.All(i => i >= 0 && i < world.Turns.Length && world.Turns[i].OwnerId == key.OwnerId), "oracle inputs");
                Require(key.Required is not null && key.Forbidden is not null &&
                    (key.Required.Length > 0) == (key.Expectation == IdentityExpectation.Answer), "expectation");

                var facts = key.Required!.Concat(key.Forbidden!).Concat(key.Alternatives ?? []).ToArray();
                Require(facts.All(f => f is not null && SafeId(f.Id) && f.Text is { Length: >= 1 and <= 512 } &&
                    f.Turn >= 0 && f.Turn < world.Turns.Length) &&
                    facts.Select(f => f.Id).Distinct(StringComparer.Ordinal).Count() == facts.Length &&
                    key.Required!.All(f => key.Oracle!.Contains(f.Turn)) &&
                    !key.Forbidden!.Any(f => key.Oracle!.Contains(f.Turn)) &&
                    (key.Expectation != IdentityExpectation.Clarify || key.Oracle!.Length >= 2),
                    "fact labels and sources");
                var family = world.Family;
                if (holdout)
                {
                    Require(key.Id.StartsWith("holdout-", StringComparison.Ordinal) && key.Shape is not null &&
                        IdentityHoldoutDesign.Shapes.ContainsKey(key.Shape), "holdout shape");
                    var shape = IdentityHoldoutDesign.Shapes[key.Shape!];
                    Require(key.Expectation == shape.Expectation && facts.All(f => f.Start is >= 0 &&
                        f.Length is > 0 && f.Start <= world.Turns[f.Turn].Text.Length - f.Length), "holdout fact spans and expectation");
                    Require(key.Expectation == IdentityExpectation.Clarify
                        ? key.Alternatives is { Length: 2 } && key.Alternatives.All(f => key.Oracle!.Contains(f.Turn)) &&
                            key.Alternatives.Select(f => f.Turn).Distinct().Count() == 2
                        : key.Alternatives is null, "holdout ambiguity alternatives");
                    Require(shape.Family != IdentityFamily.OwnerScope || key.Forbidden!.Any(f => world.Turns[f.Turn].OwnerId != key.OwnerId),
                        "holdout owner foil");
                    family = shape.Family;
                }
                var descriptor = new IdentityCaseDescriptor(key.Id, world.Id, family, key.Pair)
                {
                    Shape = key.Shape,
                    OwnerSlot = holdout ? (world.Turns[0].OwnerId == key.OwnerId ? "first" : "second") : null
                };
                cases.Add(new IdentityCase(descriptor, world, key));
            }
        }

        if (holdout)
        {
            var counted = cases.GroupBy(c => c.Descriptor.Shape!).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            Require(IdentityHoldoutDesign.Shapes.All(s => counted.GetValueOrDefault(s.Key) == s.Value.Count), "holdout shape quotas");
            Require(worlds.Any(w => w.Turns.Length >= 14) && worlds.Any(w => w.Turns.Length < 14), "holdout history length bands");
        }
        return new IdentityCorpus(revision, DigestBytes(bytes), cases.ToArray());
    }

    internal static string DigestBytes(byte[] bytes) => "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool SafeId(string? value) => value is { Length: > 0 and <= 80 } &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static void Require(bool valid, string field)
    {
        if (!valid)
            throw new InvalidDataException($"Invalid Identity corpus {field}.");
    }
}

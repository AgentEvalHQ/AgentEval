// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

namespace AgentEval.Memory.External.Identity;

internal static class IdentityHoldoutDesign
{
    internal const string Version = "identity-holdout-v1";
    internal const int WorldCount = 40;
    internal const int QuestionsPerWorld = 5;

    internal sealed record Shape(IdentityFamily Family, int Count, IdentityExpectation Expectation = IdentityExpectation.Answer);

    internal static IReadOnlyDictionary<string, Shape> Shapes { get; } = new Dictionary<string, Shape>(StringComparer.Ordinal)
    {
        ["first-name"] = new(IdentityFamily.Namesakes, 12),
        ["cross-kind"] = new(IdentityFamily.Namesakes, 12),
        ["exact-name"] = new(IdentityFamily.Namesakes, 12),
        ["alias-bridge"] = new(IdentityFamily.AliasRole, 16),
        ["role-bridge"] = new(IdentityFamily.AliasRole, 16),
        ["object-rename"] = new(IdentityFamily.Renames, 14),
        ["personal-rename"] = new(IdentityFamily.Renames, 14),
        ["owner-same-name"] = new(IdentityFamily.OwnerScope, 20),
        ["owner-parallel"] = new(IdentityFamily.OwnerScope, 20),
        ["unresolved"] = new(IdentityFamily.AmbiguityAbsence, 20, IdentityExpectation.Clarify),
        ["never-established"] = new(IdentityFamily.AmbiguityAbsence, 12, IdentityExpectation.Unknown),
        ["successor"] = new(IdentityFamily.IdentityOverTime, 16),
        ["historical-identity"] = new(IdentityFamily.IdentityOverTime, 16)
    };
}

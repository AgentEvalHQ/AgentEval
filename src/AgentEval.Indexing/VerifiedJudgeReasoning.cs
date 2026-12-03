// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

namespace AgentEval.Indexing;

/// <summary>Bounded text from the selected result's direct reasoning reference, not an invented evidence declaration.</summary>
/// <param name="Digest">The exact recorded content-addressed blob reference.</param>
/// <param name="DeclaredBytes">The producer's verified reasoning byte count.</param>
/// <param name="Status">available, withheld, capture-off, not-text or too-large; only available carries text.</param>
/// <param name="Text">Exact strict UTF-8 text or null. Empty captured reasoning remains available.</param>
public sealed record VerifiedJudgeReasoning(string Digest, long DeclaredBytes, string Status, string? Text);

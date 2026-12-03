// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

namespace AgentEval.Indexing;

/// <summary>One result-cited content reference, read only from the same verified bounded run snapshot.</summary>
/// <param name="EvidenceId">Exact cited evidence identifier; no content from another result is substituted.</param>
/// <param name="Kind">The evidence's declared kind, including future kinds that cannot be previewed as text.</param>
/// <param name="Status">available, withheld, external, not-text or too-large. Only available carries text.</param>
/// <param name="Text">Exact strict UTF-8 content, or null when not displayed. Empty captured text remains available.</param>
/// <param name="Digest">The evidence's recorded digest, if declared; never a fetched external resource's inferred hash.</param>
/// <param name="Bytes">The local blob size when inspected, otherwise null. Withheld files are not opened.</param>
public sealed record VerifiedEvidenceContent(string EvidenceId, string Kind, string Status, string? Text, string? Digest, long? Bytes);

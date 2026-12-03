# Verified result content

`Reasoning` additionally exposes the selected result's direct content-addressed
judge-reasoning reference, when recorded. It does not invent an evidence ID or
require that reference to also appear in the cited `Content` array. Its digest,
declared byte count, status and exact UTF-8 text remain separate from the verdict.
Direct reasoning shares the 64 KiB item and 256 KiB combined text budgets with
cited content; duplicate previews consume that shared budget. Oversize and binary
content return typed absence without truncation. Capture-off never supplies text.
Authorized redaction withholds reasoning even at an earlier view time and when
the redacted blob remains present. Missing reasoning stays null. The shared
reader owns all filesystem, seal, privacy and response-budget checks; UI clients
must not read blobs themselves.

The selected-result query now returns `Content` alongside the original sealed
JSON and effective decision state. Each item keeps its cited evidence identifier,
declared kind, digest and explicit preview status. This fixes the read-model gap
where a client could see that a result cited input/output/expected evidence, but
could not display the captured text through the verified query service.

Text comes from the same bounded, owned, seal-verified snapshot as the result.
Authorized redaction withholds content even if the file remains on disk or an
earlier view time is requested. External URIs are never fetched. Binary content,
uncaptured content and oversized content do not become invented answers.

The response previews at most 32 cited references, 64 KiB per local text blob and
256 KiB total. `OmittedContentItems` makes the item limit explicit. Preview limits
preserve the measured verdict; the existing 2 MiB result-response limit remains.

This is an additive query projection. It changes no AEF schema or corpus bytes.
The local validation passed all 49 MissionControl.Core tests on each of .NET 8,
9 and 10, including eight content cases for exact/empty text, privacy, tampering,
item/byte limits, binary controls and capture-off absence. These are unit guards;
they do not substitute for a real provider run or native UI acceptance.

# Original revision-2 observation fixtures

These are explicitly **synthetic telemetry** records produced by the actual
`OtlpObservationStore`, `OtlpContentPolicy` and `OtlpTraceNormalizer` at public
commit `749c5550070dda1b3bf0a5a9d839c28817d78e23`, using .NET 10 on 26 November 2026.
They are original serialized bytes; do not format them or regenerate them with
the current mapper. Their SHA-256 digests are asserted by the indexing test.

| File | Capture | SHA-256 |
|---|---|---|
| off.json | Off | 31332d5a23ec5848320d7fa5ae39a9193b3e9d83c67f7f4c404d81a674a1574c |
| on.json | On | 58891c500b5e88822e6f2393fe7b2654edf4489eeb3bec44cea846311ee81b1f |

The same decoded batch was accepted in each mode, with receiver source
`synthetic-v2-compatibility-fixture`, trace ID `0123456789abcdef0123456789abcdef`,
span ID `0123456789abcdef`, name `SYNTHETIC legacy observation`, string
`gen_ai.operation.name=invoke_agent` and integer `agenteval.span.detail_level=0`.

Revision 2 did not recognize detail levels. Off capture removed that attribute;
On retained its original content, but neither stored normalization has a
`detail.level` field. Current import must preserve that original mapping/content
provenance rather than silently re-normalize the On record or recover the Off
record's stripped attribute. These fixtures contain no evaluation outcome.

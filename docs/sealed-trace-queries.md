# Verified sealed recording queries

`ITraceQueryService` reads `traces.otlp.jsonl` from an explicitly configured AEF
source through the shared owned snapshot, run/overlay verification, existing
`OtlpJsonTraceDecoder` and `OtlpTraceNormalizer`. It does not import observations,
run an agent, fetch an external link, or infer an evaluation verdict from telemetry.
The existing `evidence spans` and `evidence fields` remain observation-only queries.

`TraceQueryRequest` names an exact source and view time, optionally an exact result
and the original `LineageBinding` (index instance/generation and run seal hash).
The query rechecks the configured index/source around the read. A missing result,
changed binding, tampered source, malformed OTLP or resource limit returns no data.
Successful absence is explicit: `not-recorded`, `recorded-empty`, an unlinked result,
and `external-recording-not-captured` are distinct from a locally linked trace/span.
No latest run, nearby result or guessed span is substituted.

The detached report retains snapshot/policy digests, view time, integrity, signer
trust, authorized missing-blob count, producer content-capture declaration and
unsealed overlay count. Target mode is the producer's recorded declaration;
`live` alone does not prove a provider call, and synthetic tests use `mocked`.
Only blobs can be withheld under AEF. The owned snapshot and verifier may copy
and hash source files within the capture budget; this query does not preview,
decode or expose blob contents. The existing AEF SEC-6 verifier enforces known
content attributes when capture is off. Producer-controlled arbitrary fields are
not certified as free of secrets; this query is not a content scrubber.

Each span has exact trace/span identity, file line and resource/scope context,
recorded parent and link edges, raw OTLP span JSON, events and normalized field
provenance. Nanoseconds and normalized integers are decimal strings, preserving
precision in JSON clients. Missing timestamps are null; backwards ranges have no
duration. Missing/invalid/conflicting aliases never supply a usable count or model.
No token total, cost, role, gate or causal verdict is guessed from names or other
fields. A resource table is referenced by the scope table, which in turn is
referenced by spans. Raw metadata is cloned once per span-bearing resource/scope;
many scopes cannot multiply a raw shared resource into intermediate allocations or
the detached response. Scope span arrays are never embedded in the context table.
Normalized provenance remains per span and still counts toward the response cap.
Contexts without recorded spans are not included; message count and explicit
`recorded-empty` availability do not imply that no metadata was supplied.

Duplicate trace/span identities and cyclic local parentage refuse the recording.
External parent/link boundaries remain external; span-link cycles do not imply
cyclic parentage. Input budgets apply across all messages, not independently per
line. Defaults/ceilings: 64 MiB owned source, 8 MiB original and re-encoded trace,
1024 messages, 4096 spans (host maximum 10000), 40000 edges, parent depth 256,
100000 aggregate JSON items (host maximum 1000000), 10000 result/evidence
declarations, and 2 MiB actual serialized report. The existing decoder additionally
limits JSON depth to 32, attributes per collection to 128 and values to 16 KiB.
Limits can be tightened, not removed. A refusal never silently truncates spans.

CLI parity uses `agenteval evidence trace --index=... --root-id=... --root-path=...
--source-id=... --at=...`, optionally `--result-id=...`. `--expect-run` requires
`--expect-instance` and `--expect-generation`; `--expect-policy` and `--expect-data`
retain authority and exact detached-report expectations. Arguments files use the
existing bounded, shell-independent format. An available recording query exits
successfully even when the recorded evaluation or a telemetry span reports failure.

This read-model foundation does not establish native timeline/inspector wiring,
actual tool or mixed-trial evidence, large-product rendering performance, OS/human
acceptance, or full G02/G03. Those remain explicit Studio acceptance work. AEF
wire schemas, corpus and the unpublished 1.0 candidate are unchanged.

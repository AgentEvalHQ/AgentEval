# AgentEval trace measurement profile

Application mapping `otlp-normalization/2` adds the profile
`agenteval-trace-measurements/1`. This is an AgentEval extension, not an assertion
that these names belong to an OpenTelemetry semantic-convention release. It
changes the derived read model; it does not change AEF core or its seal bytes.
The structural allowlist changes with these mappings, so content-policy revision
is also advanced to `otlp-content/2`. Default-off capture retains these explicit
structural fields while keeping invalid content masked. Old stored projections
keep both original revision identifiers and are never relabelled or rewritten.

The current application/content revisions are 3, adding the independent
[declared detail-level profile](trace-detail-levels.md). The measurement profile
remains `agenteval-trace-measurements/1`; its units and semantics are unchanged.

| Producer attribute | Canonical field | Meaning and wire type |
|---|---|---|
| `agenteval.span.role` | `span.role` | Explicit string such as `JUDGE`, `EVALUATOR` or `GATEKEEPER`; consensus with `openinference.span.kind` is exact. |
| `agenteval.cost.nano_usd` | `cost.nano_usd` | Nonnegative OTLP `intValue`: one billion units per USD. No floating-point conversion or currency assumption is applied by the normalizer. |
| `agenteval.cost.basis` | `cost.basis` | Producer-reported nonempty string identifying its basis, for example a dated price table. This alone supplies no amount and does not establish billing completeness. |
| `agenteval.turn.index` | `turn.index` | Producer-declared nonnegative, zero-based integer. A trial ordinal, span order, parent or model-call count is not a substitute. Its trace/producer scope must be retained when comparing coordinates. |
| `agenteval.time_to_first_token_ns` | `ttft.nanoseconds` | Producer-reported nonnegative integer nanoseconds from this span's start to its first token. This is an offset, not an epoch timestamp or inferred duration. |
| `agenteval.gatekeeper.action` | `runtime.action` | Exact reported finding action string. |
| `agenteval.gatekeeper.stage` | `runtime.stage` | Exact reported runtime stage string. |
| `agenteval.gatekeeper.policy` | `runtime.policy` | Exact reported policy identifier. |
| `agenteval.gatekeeper.reference_id` | `runtime.reference_id` | Exact reported evidence/finding reference. |
| `agenteval.gatekeeper.severity` | `runtime.severity` | Exact reported severity string. |

All integer fields keep signed 64-bit precision. Detached trace/query JSON uses
decimal integer strings, as it does for existing token counts. Recorded zero is
Present; an absent attribute is Missing. Negative values and wrong wire types
are Invalid, with their issue and attribute/profile provenance retained. A valid
alias never repairs an invalid one, and disagreeing role aliases are Conflict.
Raw span attributes remain in the sealed recording query. No USD amount is
derived from tokens, no turn is inferred, and no first-token marker is synthesized.

A visualization must separately check whether an offset can be placed inside
its recorded span interval. Present is a statement about the reported field,
not proof that timings agree, that a price is current or that a turn sequence is
complete. Missing span timing, an out-of-range first-token offset, partial turn
coverage and unreported cost basis must remain visible. Never draw unavailable
measurements as zero or mix price estimates with captured amounts without labels.

The existing `OtelGatekeeperObserver` now emits an explicit `GATEKEEPER` role on
its actionable finding spans. Routine Allow/Warn events remain governed by the
existing `ObserverEvidenceSink`; this adds no fabricated decision or evaluation
verdict. An actual judge producer should wrap its evaluation activity with an
explicit judge role and keep any nested model-call span separate. A normalizer
recognizes reported attributes, not a suggestive span name.

Existing stored observation projections retain their recorded mapping revision;
they are not rewritten. Newly normalized or seal-verified trace reads identify
revision 2. A Studio/CLI deployment must use matching versions and exact report
digests. This foundation does not prove native counter/turn/partial-fill controls,
fresh actual judge/gate recordings, installed usability or full MC acceptance.

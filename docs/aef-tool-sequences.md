# Captured expected and observed tool sequences

This optional AgentEval producer profile describes an explicitly applied tool-order
expectation and the independent tool-usage recorder. It does not change an AEF core
schema, freeze AEF 1.0, or reinterpret `TestCase.ExpectedTools` hints as an enforced
policy. Existing sealed runs are not upgraded by guessing from assertion labels,
generic expected JSON, span names or timestamps.

Supply `AefNativeContent.ToolSequence` using
`AefNativeToolSequence.Capture(expected, result.ToolUsage, match, spans)`. The producer
must use the same declared policy in its actual evaluation. `match` is `exact-order`
or `ordered-subsequence`. The optional span map uses exact call IDs; ambiguous
recordings should omit a link rather than choose a span.

With content capture on, the native writer adds one result-cited document and:

```json
{"ext":{"agenteval.toolSequence":{"version":1,"evidenceId":"<exact cited evidence ID>"}}}
```

The document contains version 1, matching mode, `nameComparison: "ordinal"`, recorder
source, expected names in declared order, observed calls in recorded order, and a
known omitted-call count. Each call retains its unique ID, name, positive order,
paired-result and reported-exception flags, optional JSON arguments/result, approval
state, executor and explicit trace/span reference. Repeated names remain separate.

`observed: null` means no observation capture; `observed: []` means recorded zero.
A paired null/void result is `resultObserved: true` with `resultJson: "null"`; a null
JSON field means no captured JSON value. A paired result is not proof of business
success, and no reported exception is not proof that an operation succeeded.
Runtime telemetry errors and evaluation verdicts remain separate.

`VerifiedResultDetail.ToolSequence` is projected from the same owned, verified,
result-cited content snapshot used by the result reader. No additional paths or
uncited documents are read. Capture off does not enumerate the supplied document.
Redaction, unknown versions, omitted previews and unavailable content do not yield
guessed calls or alignment. Known omitted observations make capture incomplete.

For complete capture, the shared projection aligns ordinal names using deterministic
longest common subsequences. A tie emits the missing expected occurrence first.
Reordering therefore appears as missing and extra occurrences. In subsequence mode,
other calls are allowed by the declaration but still visible as extra observations.
These rows describe name/order differences; they never recalculate a sealed or
effective grade, approve a pending call, or establish an execution from a name match.

Limits are 256 expected and 256 observed occurrences, 64 KiB encoded document,
8 KiB per captured JSON value with depth 32, and at most 512 alignment rows. Complete
capture requires unique call IDs and contiguous one-based order. Overflow or
ambiguity refuses rather than silently truncating. Exact span actions must still
resolve through a verified recording query; a syntactically valid ID is not proof
that the span exists in the selected recording.

The configured-provider sample in `samples/AgentEval.RecordedTools` records this
profile together with actual OTLP and per-trial AEF links. Protocol/unit fixtures
are separate from actual provider/MAF/local-tool production evidence.

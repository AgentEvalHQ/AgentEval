# Declared trace detail levels

`agenteval.span.detail_level` is an optional **per-span integer 0–4**. The
independent profile is `agenteval-span-detail/1`; its normalized field is
`detail.level`. Normalization/content revisions 3 recognize this structural field.
No AEF core, seal or corpus bytes change.

| Declaration | Intended granularity |
|---|---|
| L0 / 0 | A producer-owned logical turn |
| L1 / 1 | Agent or execution phase |
| L2 / 2 | Component, tool or recall boundary |
| L3 / 3 | Operation |
| L4 / 4 | Query or database boundary |

Use `OtlpSpanDetailLevel` and `OtlpSpanDetailLevels.AttributeName` when tagging an
existing .NET activity. This is a producer declaration for presentation, not a
verified runtime role, dependency, evaluation score, permission or trust claim.
Role classification remains independent. A category/operation/name, graph depth,
resource attribute, parent declaration or turn index never supplies a missing level.

Zero is a present L0 declaration. Missing is unknown. Negative, greater-than-four
and non-integer values are invalid, with no usable numeric value. Numeric strings
in a string-valued attribute are not coerced. This version defines no aliases;
duplicate attribute keys are refused rather than reconciled by precedence.
Consumers must retain unknown/invalid reports and exact folded memberships rather
than silently discard them or substitute L0. Pinned runtime/evaluation roles retain
their independent meaning.

Default-off capture retains valid levels and sanitizes invalid arbitrary values
while preserving an invalid-field marker and omission counts. Source locations,
attribute/profile identity and normalization revision remain inspectable.

Observation records keep their original content/grouping/normalization provenance;
import does not re-normalize old records or recover stripped attributes. Existing
unannotated AEF remains unannotated. Sealed AEF readers use the current mapping on
original verified bytes, retaining raw input and seal identity. A new projection
revision is derived data; copied query commands still bind exact report digests.

This contract supplies declared semantics. It does not establish a native detail
control, a fresh actual instrumented producer, platform usability or format freeze.

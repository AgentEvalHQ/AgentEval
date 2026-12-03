# Verified comparison queries

`IComparisonQueryService.Compare` resolves two explicit indexed source IDs through
host-configured AEF roots. It captures ordinary source files within an aggregate
64 MiB budget, verifies the indexed seal hashes and reads both identities and
comparison observations from owned copies. Index revisions are checked before and
after the work. An expected pair binding pins both hashes and the index revision;
a stale binding returns no report. The query never compares cached index scores.

The service reuses `AefComparisonReader`, `RunComparison` and the existing full-suite
compatibility evaluator. Full-definition compatibility, score eligibility, sealed
integrity and signature trust remain separate. Signature policy is not checked by
this query. The detached report omits physical locations and full definition bodies.
Every delta and pass-state-change count is withheld when the whole pair is
incomparable, including when a different matched case blocks eligibility.

The host may tighten the 64 MiB capture, 2,000-observation and 2 MiB rendered-report
ceilings. The response budget uses the actual query JSON property and enum encoding.
Cancellation, configured-root mismatches, tamper and resource refusals return no
partial comparison. Ordinary local storage ownership remains necessary; a returned
snapshot is not a guarantee that a live directory can never change later.

Intact generic AEF can lack a usable comparison observation or an explicit metric
selection. The query returns `comparison-observations-unavailable` with no data
when the shared comparison reader refuses those observations. That refusal is
distinct from sealed integrity and never becomes an uncaught parser exception or
a guessed score metric.

The matching read-only CLI route is:

```text
agenteval evidence compare --index <absolute-index> --root-id <id> --root-path <absolute-root> --source-id <baseline-id> --source-id <candidate-id> --json
```

`--strict` refuses unpinned axes. An available incomparable report returns exit 13;
query availability remains distinct from that comparison verdict. Exact copied
queries can add `--expect-instance`, `--expect-generation`, both
`--expect-baseline-run`/`--expect-candidate-run` seal hashes, and `--expect-data`.
The arguments-file route supports the same flags. There is no implicit latest run.

The comparison basis is sealed execution values. Overlay-effective decisions and
explicit view time are accessed through result detail. Selected AEF result links,
metric meaning and recorded trial counts are preserved; absent trial counts do not
become one independent sample. Confidence intervals and significance are explicitly
not established by this first projection. Full native Compare, saved selections,
statistical projection and the remaining G01 acceptance are separate work.

MissionControl.Core is unpacked composition and now references the unpacked
Results.Adapters project to reuse its parser/engine. Neither the BCL-only Results
project nor the umbrella NuGet package gains a reference to that query project.
No AEF schema or corpus change is required.

# Recorded AEF lineage query

`ILineageQueryService.Read` projects one explicitly selected, seal-verified AEF
run at an explicit UTC view time. It reuses the configured source selection,
owned ordinary-file snapshot, AEF verifier, overlay chain and effective view.
It neither scans for a latest run nor fetches cited content.

The detached report preserves gate decisions, result parents, producer-declared
decisive children, evidence citations, and exact `(caseId, path)` rollup/trial
relationships. Gate roots lead when present; otherwise `RootMode` explicitly says
no gate was recorded. Ungated result roots remain available. An optional child or
an effective override does not become a release gate or rewrite sealed causality.

Recorded states, aggregation, metric meaning, execution policy, judge/annotator
metadata, reasoning and trace links retain their recorded values. Overlay rows
retain file order, identity, verified status, view-time inclusion and shown
assurance. Unsupported current-effect semantics stay null. A trace reference is
not a decoded trace; trace diagnosis uses a separate bounded query. Signature
trust is distinct from base integrity.

Default ceilings are 64 MiB captured source bytes, 10,000 combined result/gate/
evidence/overlay nodes, 40,000 edges, depth 256 and 2 MiB actual serialized report
bytes. Hosts may tighten these limits. Missing references, duplicate IDs, cycles,
tamper and exceeded budgets refuse the whole graph. Structural traversal is
iterative and bounded before downstream verification. No partial graph is
presented as complete.

`LineageBinding` captures index instance, generation and selected run hash. Pass it
as `Expected` when navigating a comparison or reopening a selection. The query
rechecks source selection after the read. `SnapshotDigest`, `PolicyDigest` and
`At` bind a graph to its effective inputs; clients combining graph and result
detail must require those values to agree and recheck the graph after detail reads.
Same-hash appended overlays can change the snapshot without changing the index.

The matching CLI is `agenteval evidence lineage --source-id=... --at=...` with
the existing explicit index, allowed-root and optional trust-policy arguments.
`--expect-run` requires `--expect-instance` and `--expect-generation`;
`--expect-data` guards the exact detached report. It shares the Core service,
JSON budgets, authority checks and read-only behavior. An available recorded gate
outcome is data; only the comparison command uses incomparable exit 13.

This adds no AEF schema, corpus, release or publication decision. A trial selector
is one consumer of the graph, not completion of full Mission Control lineage,
judge/policy/trace lenses or usability acceptance. Trial ordinals do not pair
observations across separate runs.

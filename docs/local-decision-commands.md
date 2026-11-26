# Local decision previews and recording

The shared local authoring services reuse the existing AEF verifier, bounded owned
snapshots, overlay writer and effective-view rules. They append decisions to a
sealed run; original results, measurements and producer gate decisions remain
sealed facts. This adds application services and CLI behavior without changing
the AEF schemas or conformance corpus.

`IAefDecisionJournal` owns a bounded preview/append/seal transaction for an
explicit local directory. `IDecisionCommandService` adds configured-root,
source/index, declared subject/version, view-time and catalogue binding for
native hosts. Studio calls that public command service in-process.

```mermaid
flowchart LR
    CLI[Explicit decide command] --> Journal[IAefDecisionJournal]
    Native[Native decision editor] --> Command[IDecisionCommandService]
    Command --> Source[Existing configured source and identity readers]
    Command --> Journal
    Journal --> Existing[Owned snapshot, verifier, overlay writer, effective view]
```

The supported action kinds are `approve`, `reject`, `override`, `adjudicate`,
`acknowledge`, `accept_baseline` and `waive`. Existing AEF target/state rules
apply. Every local command requires an explicit identity and reason. Identity is
bounded to 256 characters, reason to 4096 and target identifiers to 1024. Invalid
Unicode is refused rather than replaced. Blob privacy actions and annotations
remain separate workflows.

Preview captures and verifies bounded owned temporary bytes without changing the
source evidence, overlay journal or index. Its immutable capability lasts five
minutes and can be recorded only by its originating journal for the same local
directory. It is an in-process capability; displaying its JSON does not create a
portable authorization token. A native preview also carries an immutable host
scope for the exact source, index generation, subject/version, view and configured
catalogue. Changed scope, source bytes, target, policy, signer or expiry refuse
the write. A new profile/service requires a new preview.

Record rechecks authority and the full source snapshot immediately before
appending. Event time is assigned at Record, independently of the inspected
effective-view time. A decision recorded after a past view remains outside that
view until the user explicitly advances it; recording never rewrites view time.
Cancellation is honored before append. Once append begins, the service completes
verification and reports a committed receipt or an uncertain write; it does not
cancel into an automatic retry.

Writers using this service coordinate the complete transaction with a named
mutex keyed by the normalized absolute directory in the operating-system mutex
namespace. Direct low-level writers, path aliases outside that naming boundary,
external editors and different OS namespaces do not acquire that mutex. Local
storage ownership remains required. Verification checks observed changes and
refuses unsealed tails rather than adopting or repairing them.

If append or signing fails, forensic bytes may remain. `AefDecisionException`
exposes a stable path-free code and `WriteMayHaveOccurred`. The transaction
boundary classifies signer timeouts and custom managed signer exceptions the same
way once append has started. The configured adapter maps that case to `decision-write-incomplete`, with no replacement
receipt. Inspect and verify the journal before any explicit recovery. Successful
recording returns the event/batch, unchanged base hash and before/after snapshot
digests. If the index changes after commit, the receipt is retained with
`SourceStillCurrent=false`; refresh the original selection rather than retrying.

Signing configuration is host-owned. Neither an event's signed claim nor a local
identity input establishes team authentication. Preview distinguishes the signing
claim, configured key trust, predicted reader assurance and predicted scoped
requirement-waiver authority. Receipt reports the actual verified assurance and
authority. An untrusted/self-attested requirement waiver can be an attributed
recorded event while remaining unauthorized for requirement status. A waiver does
not replace a numeric measurement. The configured adapter accepts only known
catalogue requirements.

The CLI uses the same journal:

```powershell
agenteval decide ./run --kind acknowledge --by reviewer-1 --reason 'Reviewed the recorded evidence' --preview --json
```

After inspecting the preview, an explicit command can bind all reviewed bytes:

```powershell
agenteval decide ./run --kind acknowledge --by reviewer-1 --reason 'Reviewed the recorded evidence' --expect-run-hash <runHash> --expect-snapshot <snapshotDigest> --expect-policy <policyDigest> --json
```

`--key` supplies a local P-256 signing key and `--policy` an explicit reader trust
policy. Key material and key-file paths are absent from preview/receipt reports.
`--expires` is required only for waivers; `--state` is required only for
override/adjudicate. Acknowledgement and baseline acceptance are recorded events;
the journal itself does not choose a comparison pair or a baseline policy.

An indexed selection uses the same root-level command without a positional run
directory. This mode calls `IDecisionCommandService`, including its in-transaction
root/source/index/subject checks. It does not reconstruct a source path in a
client, initialize an index, or make an existing read-only evidence verb writable.

```powershell
agenteval decide --index C:\workspace\derived.sqlite --root-id workspace --root-path C:\workspace\evidence --source-id <sourceId> --expect-instance <indexInstance> --expect-generation <generation> --subject <sealedSubject> --version <sealedVersion> --at <viewTimeUtc> --expect-run-hash <runHash> --expect-snapshot <snapshotDigest> --expect-policy <policyDigest> --kind acknowledge --by reviewer-1 --reason 'Reviewed the selected evidence' --preview --json
```

Every selector comes from the inspected, verified selection. Indexed mode requires
all of the binding above. When `--catalogue` is supplied, its absolute path and
`--expect-catalogue` source digest are required; requirement targets must exist in
that catalogue. An optional `--policy` is also absolute and bounded. A changed
index, source, subject/version, snapshot, catalogue or policy refuses the command.

After review, removing `--preview` is a new explicit record request against those
same constraints. The CLI creates its own local preview capability; it does not
deserialize a native capability or grant portable authorization. Its timestamp
is assigned at commit. The inspected view time stays unchanged, including a past
view. JSON adds path-free `selection` metadata and, after recording,
`sourceStillCurrent`; a committed receipt remains successful if the index changes
immediately afterward. No retry, journal repair or view-time advance is automatic.

Indexed result/lineage queries and the evidence requirements command use the explicit
`declared-decision-time/1; privacy=current` projection. State overrides,
adjudications and reviews take effect only when their declared `at` is at or before
the inspected view time. Eligible events retain file order, including backdated
declarations; declared times do not prove when bytes were physically recorded.
Full verified history and assurance remain visible, waiver intervals retain their
existing rules, and current authorized privacy redactions apply even to past views.
Time travel never restores withheld content. Query reports label the projection;
requirement aggregation refuses mixed canonical/historical snapshots.

Canonical `aef view`, the default `RequirementEvidenceReader()` and the AEF format
retain their existing semantics. Query hosts opt into the historical reader
explicitly. Recording a new decision while inspecting the past does not advance
that view; inspect its receipt/history or explicitly choose a later view time.

The shared backend/CLI foundation does not establish native editor/inbox,
installed application, human usability, full Mission Control or release
acceptance. Those retain their separate implementation and evidence gates.

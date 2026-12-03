# Checkpoint planning: local unpublished candidate

`CheckpointPlanBuilder` produces canonical AEF `checkpoint` and `run-plan`
documents from a strict versioned recipe and a resolved exact subject. The shared
`CheckpointPlanningService` adds explicit configured source authority, bounded
snapshot verification, adoption and a workspace-owned immutable draft store. The
CLI uses these same components. Native Studio composition and full G05 acceptance
are still being implemented; no stable format freeze or publication is implied.

Planning does not invoke an agent, contact a provider, resolve credentials, approve
spend or start the Runner. The preview uses the existing bounded temporary snapshot
adapter and removes those owned copies. It creates no durable output, source
evidence, journal events or jobs. The explicit evaluation time remains part of the
reviewed input; historical planning is not current spend authorization.

## Explicit configuration

Load `CheckpointPlanningConfiguration` from an ordinary absolute JSON file with
`schemaVersion: "1.0"`, `workspaceId`, `index`, `roots`, `templates` and `store`.
`roots` contains `{id,path}` AEF roots; `templates` contains `{id,path}` recipe
references. Optional `catalogue` and `policy` name the requirement catalogue and
public trust policy. All referenced paths must be absolute. The store must be a
dedicated directory disjoint from every configured evidence root, not an ancestor
or descendant. Loading never initializes an index or creates the store.

Optional `aliases` declare `{requestedVersion,subject}` entries. `subject` holds
`ref`, exact `version` and optional `image`, `deployment` and credential-free
`endpoint`. This is explicitly configured host authority, not inferred from an
index's order or from a filename. The service resolves once and records the request
and resolution time. Without a matching mapping, `latest` refuses. Configuration,
template, catalogue, policy or index revision changes invalidate the capability,
even when no adoption candidates were selected. Native hosts add a profile guard;
copied CLI commands can bind that same file with `--authority-file` and its hash.

## Versioned recipes and canonical output

A recipe has `schemaVersion: "1.0"`, typed `ref`, exact `version`, `lanes`,
`ruleSources`, `suites`, `execution` and `limits`. Optional fields are `description`
and `comparisonOnlyLanes`. It is external producer configuration, not a new AEF
wire document. Unknown fields refuse. Its exact original UTF-8 bytes identify it.

Each lane uses the existing canonical checkpoint fields with empty `runs` and one
explicit rule source `{ref,version}`. All four rule kinds retain their parameters:
threshold, severity, comparison and evidence-present. Requirements map to an
explicit catalogue; freshness is the exact shortest declared number of seconds.
The provisional duration correction preserves 90 seconds and nanosecond boundary
comparisons. No threshold is inferred for a comparison-only family. Suite entries
use canonical run-plan fields and must name their lane and exact ref/version;
declared content digests remain exact. An absent digest is not labelled frozen.

An in-memory edit requires a new template ref/version. The original file is never
edited by planning. Saving persists the original effective recipe bytes alongside
the generated checkpoint and plans, so reopening retains the exact rule sources,
baseline pointers, comparability axes, requirements and policy identities.

## Verified adoption and missing work

Requests name source IDs and their exact index-instance, generation and run-hash
bindings. Each source is resolved under configured root authority and captured at
use time. Eligible evidence is intact, sealed, completed, live and for the exact
subject/version, deployment and configured suite/version/digest. Freshness is
checked without rounding. Refusals identify stale or future capture, superseded
version, mismatched subject/deployment/suite and duplicate copies of one run.
Tampered, unsealed, unsafe, changed or over-budget captures refuse as a whole.

Adopted references use `adopted:<sourceId>`. Failed eligible evidence remains
failed. Existing canonical lane and decision functions produce an explicitly
labelled projected decision; the manifest remains `planned`, with no recorded
decision or spend approval. Comparison baselines are explicitly selected separately
from the single candidate and keep their exact sealed hashes and axes.

No missing suite work returns no run plan, rather than an invalid empty plan.
Evidence-present rules requesting multiple runs schedule the missing count across
separate canonical plans; a plan never repeats the same exact suite. At most eight
jobs can be planned. Counts exceeding the bound refuse instead of returning a
partial plan. `run-plan.json` is first, followed by `run-plan-2.json` through
`run-plan-8.json` when needed. Each remains an ordinary canonical AEF run plan.

Other bounds: sixteen templates, sixty-four aliases, sixty-four lanes, eight
explicit evidence selections, sixty-four MiB captured source bytes and 100,000
result/lane pairs. Each configuration, referenced document and produced file is
at most one MiB. These bounds are visible in the preview and are not completeness
claims about unselected evidence.

## Save, reopen and actual CLI

`CheckpointPlanningStore` creates a marker bound to the explicit workspace owner.
It refuses a preexisting nonempty unowned root and nonordinary entries. Save holds
an exclusive writer lease, reverifies authority and exact preview bytes, writes
new files with durable flushes, then atomically moves the owned staging directory
to a checkpoint-ID-derived destination. An existing checkpoint identity always
refuses: saved, sealed or decided bytes are never replaced. A precommit failure or
cancellation removes only its own ordinary staging files. After successful atomic
publication the known receipt survives cancellation or a later context change.
Reopen verifies original file hashes and can require the reviewed fingerprint.

`agenteval checkpoint-plan preview|save|open` accepts `--config` and emits one
bounded JSON outcome. Preview/save use `--request-json`, encoded by the shared
`CheckpointPlanningRequestJson` codec. Save requires `--expect-authority` and
`--expect-fingerprint` from the preview. Open uses `--checkpoint-id` and can require
`--expect-fingerprint`. An edited recipe uses exactly one of `--template-json` or
`--template-file`; the latter preserves large exact inputs without shell
truncation. `--arguments-file` uses the existing closed token-array format and
refuses nested argument files. `--json` is accepted for consistent native copying;
these commands always emit structured JSON. Each file result includes its exact
UTF-8 text and SHA-256, not a normalized approximation. Read-only preview/open
entry points also bypass the global diagnostic file writers.

Draft identity and a projected outcome do not establish signature trust, human
approval, installed-platform usability or current execution readiness. G06 must
separately analyze the actual target, bind explicit spend approval and reject
changed inputs. G07 owns actual Runner execution. Neither is implemented by the
planning command. The owner requested stopping after complete G05 and handoff,
before beginning those later tasks.

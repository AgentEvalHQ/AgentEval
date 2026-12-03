# Identity memory benchmark

AgentEval Identity is a standalone experimental benchmark for black-box memory evaluation. It asks whether a
reader can attribute facts to the correct referent, owner, or time. The embedded pilot has 30 synthetic questions
across 18 worlds. Its families cover namesakes, aliases and roles, renames, owner scope, ambiguity and missing
facts, and identity over time. Matched pairs flip a deciding cue. Use the pilot to test integration and inspect
failure modes. A larger independently reviewed holdout and live calibration are follow-on work.

## Run from the CLI

```powershell
agenteval bench identity --list-cases
agenteval bench identity --dry-run --arm full-history --question-ids pilot-owner-jules-badge-north
agenteval bench identity --arm full-history --question-ids pilot-owner-jules-badge-north --aef ./identity-aef
```

The first two commands work offline. Dry run validates the selected arm's context budget and prints the
ordered case IDs, corpus and selected-input hashes, rubric version, and logical client-call bounds.
Provider transports can apply their own retry policies.
Use `--question-ids-file` with one ID per line to reuse an exact cohort. IDs are case-sensitive and duplicates
are rejected. Omitting the selection uses the whole pilot. The measured command uses the configured
AgentEval chat provider for the reader and judge. [Provider setup](../../getting-started.md)

| Arm | History delivered to the reader |
| --- | --- |
| `full-history` | All authored turns for the asking owner. This is the default. |
| `no-memory` | Only the question. |
| `lexical` | Up to four owner-visible turns ranked by unique query-token overlap, delivered in authored order. |
| `name-only` | Surface-name matches across synthetic scopes. This intentionally exposes namesake distractors. |
| `oracle` | Authored context sufficient for the expected answer or uncertainty behavior. |

The CLI writes safe JSON under the workspace's `.agenteval/identity/` folder and sealed AEF under
`.agenteval/aef/` by default. `--root` sets the workspace and `--aef` sets the AEF directory.
Use `--subject` and `--subject-version` to record the evaluated subject's identity, and the standard AEF
options for signing and content capture. `--aef-content on` allows AEF to attach the safe native JSON.
The JSON and AEF diagnostics exclude question text, prompt contents, answer text, and adjudication keys.
Use `agenteval aef verify <run-directory>` to check either arm. [AEF operator guide](../../aef.md)

A completed execution with usable measurements exits successfully even if answers are wrong. A completed
execution with zero measured answers exits 11. An interrupted execution preserves the frozen roster and any
completed rows with the AEF run marked aborted. Identity has no release gate.

## Run sample T1 with all four exports

```powershell
dotnet run --project samples/AgentEval.Samples -- --sample IdentityBenchmarkDemo
dotnet run --project samples/AgentEval.Samples -- --sample IdentityBenchmarkDemo --mock
dotnet run --project samples/AgentEval.Samples -- --sample IdentityBenchmarkDemo --mock --preset pilot
```

The first command uses your configured provider. The second runs an offline control. The sample runs the same
question under full history and name-only, prints one JSON, HTML and PDF path per arm, and seals one AEF
run per arm. HTML and PDF share the AEF run ID and hash. The offline fixture gets the answer right in both arms
and records reader-context exposure only in name-only. The fixture's evidence records mocked target mode.
The third command runs all 30 pilot questions per arm with scripted replies and actual context selection.

## Evaluate a memory system

Prepare with `IdentityBenchmark.Prepare(IdentityArm.Subject, questionIds)` and call `RunAsync` with a callback
and an `IChatClient` judge. Create fresh isolated state for each callback invocation. Ingest raw
`IdentitySubjectInput.History` by `OwnerId`, preserving its session and turn coordinates. Ask
`IdentitySubjectInput.Question` within `IdentitySubjectInput.OwnerId` after ingestion finishes. A subject
needs separate owner scopes to execute the owner-scope cases. Use `Cases` to select supported families
before running and preserve that selection in the result.

Return the answer in `AgentResponse`. To measure reader context, supply `QuestionEvidenceEnvelope`
in `AdditionalProperties` under its standard key and populate `AnswerContext`. An exact source coordinate
with exact whole-turn text can prove exposure. If the envelope covers every context item actually shown and every
item is verbatim, set `IdentityBenchmark.ContextAttestationKey` to `IdentityBenchmark.CompleteVerbatimContext`.
Resolvable whole-turn references then suffice. An empty attested context records absence. Missing or partial
instrumentation can leave the context outcome unknown. Retrieved items contribute only when actually delivered.

## Run a pinned holdout

The separately maintained holdout format covers 200 questions in 40 worlds. Every world uses two
owner keys. The loader checks the roster, shapes, timestamps, evidence spans, and exact corpus digest
before a provider is configured. Select a hash-pinned corpus explicitly to keep pilot results comparable.

```powershell
agenteval bench identity --holdout ./holdout.json --holdout-sha256 sha256:<digest> --dry-run
agenteval bench identity calibrate --holdout ./holdout.json --holdout-sha256 sha256:<digest> --runs <no-memory> <full-history> <lexical> <name-only> <oracle>
```

`calibrate` reads sealed AEF directories locally and emits cohort counts, gate outcomes, and paired
accuracy differences with world-clustered intervals. The holdout lexical arm uses BM25 with four
owner-visible turns. The report distinguishes a clean measured comparison from a fixture or an
incomplete comparison. A measured comparison requires matching recorded deployments and models
across all five arms. Use `--wrong-weight 5`, `10`, or `20` to include descriptive utility.
Independent review of the corpus and keys is a separate admission step.

For a black-box holdout subject, prepare the subject arm and invoke `RunScopedAsync` with a factory
for `IIdentityWorldSession`. Instantiate an isolated world, ingest both histories through
`IngestAsync`, and route every `AskAsync` through the asking owner's key. The runner preserves the
requested case order and disposes the world sessions. The result includes per-shape and owner-slot
summaries, complete and partial context coverage, and cross-owner exposure.

## Read the results

- **Answer outcome** records correct, wrong, abstained, or unmeasured. A confirmed forbidden assertion is
  wrong. Unknown and clarification are correct when the case calls for that behavior.
- **Exposure** records present, absent, and unknown for the answer, reader context, and their union.
  Rates use the cases with observed exposure status. Coverage includes the unknown count.
- **Accuracy** divides correct by measured answers, including abstentions in the measured denominator.
  The report withholds accuracy for interrupted or wholly unmeasured runs.
- **AEF** binds the frozen corpus, ordered selection, arm, and rubric. `agenteval.identity` in the case
  extension records safe per-question observations. `agenteval.identity.diagnostics` in the summary
  records aggregate and per-family cohorts. Inspect paired cases with the same roster across arms.

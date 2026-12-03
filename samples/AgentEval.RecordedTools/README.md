# Record real tools and recoveries

This standalone sample uses the configured provider, a real MAF tool loop and
local file/calculation tools. It retains actual Activities as OTLP and links each
trial to its exact invocation span through the production incremental AEF writer.
There is no fake client, response replay or offline replacement in this command.

Read `expected.json` before running. Three sequential trials use the same output
and tool-order oracle; a declared persistent outage in trial 2 makes the environment
different. Expected recovery/failure is a hypothesis. Preserve actual outcomes.
This is a controlled reliability/wiring smoke, not IID quality sampling.

Configure the normal `AI_INFERENCE_PROVIDER` variables and run:

```powershell
dotnet run --project samples/AgentEval.RecordedTools -c Release -- --run <new-absolute-ignored-output>
```

Expect about 30–90 seconds. The 300-second process deadline, 90-second trial
deadline, 128 output tokens/call, six actual HTTP requests/trial, four local tool
executions/trial and recording limit are enforced. SDK retries and redirects are
disabled. Minimal-reasoning negotiation remains inside the actual HTTP cap.
No cloud action or hosted CI is required.

Before sealing, the sample validates its OTLP with the shared strict decoder.
Identical repeated Activity tags from SDK negotiation export as one exact value;
conflicting repeated values or unsupported tag types refuse export. They never
weaken the reader or replace a failed provider/tool outcome from an instrumentation callback.

Each trial also cites a versioned captured tool-sequence document: the same
explicit ordered expectation used by the code oracle, independent observed calls,
exact call IDs and paired arguments/results. Repeated names remain separate
occurrences. Only a unique recorded `gen_ai.tool.call.id` supplies an optional
supporting span link; ambiguous or absent IDs never use a name/time guess.
The shared reader's alignment is descriptive and does not regrade the sealed result.

The output contains versioned inputs, sealed AEF and an execution receipt. Raw
request/response bodies go to local `provider-trial-N.jsonl`; never commit those.
No HTTP headers or credentials are captured. Review AEF content before sharing it.
Only the declared controlled public inputs belong in this sample.

The process exits 0 for a complete, intact run even if a measured evaluation fails.
Read result states and the recorded gate for the domain outcome. An interrupted
or failed producer exits 3 and keeps its evidence. Source/headless replay checks
and native installed/OS/human acceptance are separate from this real production.

## Record actual runtime enforcement and a model judge

`--runtime <new-absolute-ignored-output>` is a separate opt-in mode. Read
`runtime-expected.json` first. It reuses the existing target/local tools, adds
`UseGatekeeper(Terminate)` with `ForbiddenToolGate`, and invokes the existing
`AnswerCorrectnessMetric` through a separately bounded configured-provider client.
The two cases allow doubling, then block it. Domain completion, actual tool-body
execution, runtime findings and the LLM judge keep separate results. No observed
block means enforcement is NotMeasured; a tool body that never ran alone proves
no enforcement. Unreadable/failed judge replies also remain NotMeasured.

The producer retains the actual Gatekeeper source and explicit JUDGE wrapper;
nested chat activities remain Model spans. Named metrics cite their exact
observed judge/finding references through the incremental writer. A case wrapper
without a semantic role stays unclassified. The target invocation declares its
single actual user turn as index zero. Cost and first-token timing are absent:
nonstreaming response latency is not first-token timing and no price is inferred.
The runtime mode explicitly returns no rate from the harness's invocation-owned
`PricingResolver`, preserving observed tokens/model and unpriced availability.
Setting the writer's `CostPolicy` to null alone does not disable earlier harness
estimation; the original v1 recording exposed that distinction and remains valid
historical evidence with its separately labelled legacy estimates.

Maximum execution: two sequential cases, 18 actual HTTP requests overall, 128
output tokens per request, 90 seconds per case and 210 seconds per process. SDK
retries/redirects are disabled; reasoning negotiation and judge parse retries
stay inside these caps. The expected domain gate can fail while runtime
enforcement works. Exit zero means completed/intact production, not acceptance
of every recorded hypothesis. Raw bodies stay ignored. Retain actual AEF and
outcomes if the model does not attempt the blocked tool or the provider fails.

## Record explicit L0–L4 boundaries over a real database

`--runtime-details <new-absolute-ignored-output>` opts into
`runtime-detail-expected.json`. It preserves the original runtime mode and uses
the same bounded configured-provider target, local tools, enforced Gatekeeper
and built-in judge. The calibration input is a physical SQLite database; the
successful retry executes a parameterized read-only SELECT and verifies that
its frozen bytes remain unchanged.

Only producer-owned boundaries declare levels: the submitted logical user turn
L0, agent invocation L1, executed tool body L2, read/double/judge operation L3 and
SQLite query L4. The post-turn judge stays outside the turn scope. Original case,
SDK/MAF/model/runtime-gate Activities retain their own unreported detail level;
the recorder never annotates them from category, name or graph depth. Real
start/completion/failure events support recorded timeline inspection.

Read the expected outcomes and caps before execution. Two sequential cases have
a hard maximum of 18 HTTP requests overall, 128 output tokens per call, four
tool bodies per case, 90 seconds per case and 210 seconds per process. There is
no run-level retry or offline replacement. Preserve a deviation as evidence.
The new version is a controlled wiring smoke, not a quality or IID claim.
The SQLite input, source manifest, declared fields and actual outcomes are
retained with the sealed AEF. Raw provider bodies remain local and ignored.

The offline boundary tests execute actual SQLite/files/tools/Activities but do
not substitute for a configured-provider run or native/human acceptance.

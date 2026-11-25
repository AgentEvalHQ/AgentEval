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

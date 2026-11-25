# Record a case or trial's supporting execution

The incremental `AefEvalWriter.Session` now exposes `AddTraces(JsonObject)` and
`AddWithTrace(TestResult, caseId, AefTraceLink, ...)`. Capture actual OTLP/JSON
TracesData and pass its original trace/span identity before closing the run.
The existing production writer enforces content-capture policy and verifies
local references before sealing. No AEF schema or corpus change is involved.

Each exact trial retains its own link. A case rollup does not inherit a trial's
span, and case assertion/metric children do not claim to evaluate that span.
Existing `Add` overloads and absent-recording behavior are unchanged. A trace
reference without local recording remains an external reference as AEF permits;
it is never fetched or replaced. Once local recording exists, a missing exact
trace/span refuses completion.

`samples/AgentEval.RecordedTools` exercises this path with a live configured
provider, real local tools and an explicit fault schedule. Its expected JSON and
code checks precede execution; raw captures stay in ignored local storage.

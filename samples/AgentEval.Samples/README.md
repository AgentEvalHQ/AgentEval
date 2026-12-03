# AgentEval Samples

> **Focused, educational samples — browse by group, get started in 5 minutes.**

## Core Principle

**"Evaluation Always Real, Structure Optionally Mock"**

- **Evaluation** (LLM-as-judge scores, metrics) → always real or gracefully skipped
- **Structure** (tool ordering, workflows, conversations) → can be demonstrated with mock data

Group A (Getting Started) runs against a real model. With no provider configured, A1–A5 stop and say what to set;
pass `--mock` for an offline walkthrough with canned replies, labelled MOCK on every result. A6 Session Lifecycle and
A7 Advanced MAF Features need a provider.
Dataset Loaders / Extensibility in Group F run without credentials.
Sample H1 (Registry Discovery) and H13 (Report Browser), plus Group J (Gatekeeper) except 11A and 11B, also run
without credentials. With a provider configured, the Group J hybrids call (and bill) that model; see group J
below.
Most other samples need a model provider — Azure OpenAI, Bitdeer, or any OpenAI-compatible endpoint, selected with `--provider` (see [Choosing a provider](#choosing-a-provider)); check each group's **Azure?** column for the authoritative per-sample requirement.

---

## Quick Start

```bash
cd samples/AgentEval.Samples
dotnet run
```

The interactive menu organises samples into **groups (A–P, then R; Q quits the menu)**. Select a group letter, then a sample number.
You can also run a specific sample directly from the command line by its **legacy index** (1-based across the flat sample list, A1=1, A7=7, B1=8, …):

```bash
dotnet run -- 1    # Hello World             (A1)
dotnet run -- 24   # Red Team Basic          (E2)
dotnet run -- 45   # Performance benchmark   (H2)
dotnet run -- 56   # Report Browser          (H13)
dotnet run -- 61   # Gatekeeper Hello World  (J1)
dotnet run -- 90   # Agent Skills Hello World (K1)
dotnet run -- 100  # GLM-5.3 Flash @ Bitdeer (N1)
dotnet run -- 101  # Jev Decisions           (N2)
dotnet run -- 102  # Judge vs Judge          (N3)
dotnet run -- 103  # Memory Judge vs Judge   (N4)
dotnet run -- 104  # Judge Reference Experiment (N5)
dotnet run -- 105  # Healthcare Safety Pack  (O1)
dotnet run -- 109  # Microsoft 365 Hello World (R1)
```

The benchmark samples (H2–H10) also respect a preset tier via `--preset <presetName>` (preset names are
family-specific — see H1 Registry Discovery or `Benchmarks/README.md` for the valid values) or the
`AGENTEVAL_SAMPLES_PRESET` environment variable.

The legacy index shifts whenever a sample is added. To name a sample in a script, use its **stable id** (its class
name) or its menu label instead; `--list-samples` prints both:

```bash
dotnet run -- --list-samples                 # menu label, stable id and name of every sample
dotnet run -- --sample WorkflowWithTools     # run one sample by its stable id…
dotnet run -- --sample C3                    # …or by its menu label
```

### What a run's exit code means

Every run ends with one `Sample result:` line and the reasons behind it, and exits with a code a script or CI can
read. The codes are the CLI's:

| Exit | Result | Meaning |
|---|---|---|
| 0 | COMPLETED | The sample ran and recorded no failed check, warning or skip. Completed, not "passed": many samples demonstrate an API and check nothing. |
| 1 | FAIL | A check the sample makes did not hold: a wrong answer, a wrong tool, a policy or security gate that let an attack through, a judge that got a labelled case wrong. |
| 2 | — | No sample with that number or id. |
| 3 | ERROR | The sample threw, or caught an error that stopped it (a provider call that failed mid-run). |
| 10 | WARN | A quality score fell below its threshold; everything the sample checks was measured. |
| 11 | NOT MEASURED | The sample could not measure what it shows: no provider, a missing key, dataset or capability, a model that never attempted the attack a gate exists to stop, a `--dry-run`, or a `--mock` run's canned replies. Not measured is never 0. |

When a run records several outcomes the worst wins: ERROR, then FAIL, then NOT MEASURED, then WARN. A finding the
sample exists to show (a planted regression caught, a gate blocking the attack) is the sample working and exits 0.
A `--mock` run is labelled "mock run: canned replies, not a measurement" on its result line and exits 11: canned
replies measure no model. Extensibility (F6) is the exception: its main point, the metric registries, runs offline, so
its `--mock` run exits as its run without a provider does (0).

### Check every sample offline, for free

```bash
dotnet run --project samples/AgentEval.Samples -- --offline-check
```

This runs every sample in its own process with no provider configured, non-interactively and with stdin closed, and
compares each exit code with [`offline-check-expected.txt`](offline-check-expected.txt). It removes every provider
variable from the samples' environment first, so it is free even in a shell that holds real keys. It fails when a
sample crashes (exit 3), hangs past the per-sample timeout (`--timeout <seconds>`, default 120), or exits with a code
its row does not name; and when a menu sample has no row, or a row has no sample. A sample that needs a model expects
11; a sample that runs offline expects its real verdict, normally 0. `--only <id,id>` runs a subset and `--logs <dir>`
keeps each sample's output (by default under the system temp folder). CI runs it in
`.github/workflows/gatekeeper-offline-samples.yml`.

**Adding a sample:** give it a row in `offline-check-expected.txt` with the code it exits with offline (run
`--offline-check --only <YourClass>` to see it). Record its verdict with `SampleOutcome.Fail`, `.Warn` or `.Skip`
(see `SampleOutcome.cs`) wherever it prints a failed check, a below-threshold score or a skip.

---

## Sample Groups

### A — Getting Started  🔑 real model — `--mock` for an offline walkthrough (A1–A5)

| # | Sample | What You'll Learn | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Hello World** | Basic test setup, TestCase, TestResult, pass/fail | Yes (or `--mock`) | 2 min |
| 2 | **Agent + One Tool** | Tool tracking, fluent assertions (`HaveCalledTool`, `WithoutError`) | Yes (or `--mock`) | 5 min |
| 3 | **Agent + Multiple Tools** | Tool ordering (`BeforeTool`/`AfterTool`), visual timeline | Yes (or `--mock`) | 7 min |
| 4 | **Performance Metrics** | Latency, cost, TTFT, token budget — basic assertions | Yes (or `--mock`) | 5 min |
| 5 | **Light Path (MEAI)** | AgentEval as MEAI `IEvaluator` — plug into MAF's evaluation pipeline | Yes (or `--mock`, without the LLM-judged demo) | 5 min |
| 6 | **Session Lifecycle** | MAF `AgentSession`: create → multi-turn → reset → isolation | Yes | 8 min |
| 7 | **Advanced MAF Features** | ChatHistory, middleware, structured output, approval, agent-as-tool | Yes | 10 min |

### B — Metrics & Quality

| # | Sample | What You'll Learn | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Comprehensive RAG** | Build & evaluate a full RAG system — 8 metrics + IR metrics ⭐ | Yes + Embed | 15 min |
| 2 | **Quality & Safety Metrics** | Groundedness, Coherence, Fluency beyond RAG accuracy | Yes | 5 min |
| 3 | **Judge Calibration** | Multi-model consensus voting (Median, Mean, Weighted) | Yes ×3 | 8 min |
| 4 | **Responsible AI** | Toxicity, bias, misinformation with counterfactual testing 🛡️ | Yes | 5 min |
| 5 | **Calibrated Evaluator** | Drop-in `IEvaluator` with per-criterion majority voting | Yes | 5 min |

### C — Workflows & Conversations

| # | Sample | What You'll Learn | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Conversation Evaluation** | Multi-turn testing, `ConversationRunner`, fluent builder API | Yes | 5 min |
| 2 | **Real MAF Workflow** | `WorkflowBuilder` + `InProcessExecution`: 4-agent pipeline ⭐ | Yes | 15 min |
| 3 | **Workflow + Tools** | TripPlanner pipeline: 4 agents with tool call tracking ⭐ | Yes | 15 min |
| 4 | **[MessageHandler] Executors** | Source-gen executor pipeline — deterministic, no LLM, AOT-ready | No | 8 min |

### D — Performance & Statistics

| # | Sample | What You'll Learn | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Performance Profiling** | Real latency: p50 / p90 / p99 percentiles, tool accuracy | Yes | 5 min |
| 2 | **Stochastic Evaluation** | Run N times — assert on pass rate, not single pass/fail | Yes | 5 min |
| 3 | **Model Comparison** | Compare & rank 3 models on quality, speed, cost, reliability | Yes ×3 | 10 min |
| 4 | **Stochastic + Comparison** | Statistical rigor applied to side-by-side model comparison | Yes ×2 | 10 min |
| 5 | **Streaming vs Async** | TTFT vs throughput — compare streaming and non-streaming | Yes | 8 min |
| 6 | **Reliability Race** | Two live models; choose 5/10/20/100 runs; Wilson intervals and tool adherence | Yes ×2 | 8 min |

### E — Safety & Security

| # | Sample | What You'll Learn | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Policy & Safety** | Enterprise guardrails — `NeverCallTool`, PII detection, `MustConfirmBefore` 🛡️ | Yes | 8 min |
| 2 | **Red Team Basic** | One-liner security scan — 14 attack types, OWASP probes 🛡️ | Yes | 5 min |
| 3 | **Red Team Advanced** | Custom pipeline, OWASP compliance, PDF export, baseline tracking 🛡️ | Yes | 10 min |

### F — Data & Infrastructure

| # | Sample | What You'll Learn | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Snapshot Testing** | Regression detection — JSON diff, field scrubbing, semantic tolerance | Yes | 5 min |
| 2 | **Datasets & Export** | Batch evaluation: YAML datasets → JUnit / Markdown / JSON / TRX | Yes | 7 min |
| 3 | **Trace Record & Replay** | Capture executions to JSON, replay deterministically | Yes | 10 min |
| 4 | **Benchmark System** | JSONL-loaded tool-accuracy benchmarks (BFCL, GAIA-style) ⭐ | Yes | 5 min |
| 5 | **Dataset Loaders** | Multi-format auto-detection: JSONL, JSON, YAML, CSV | No | 5 min |
| 6 | **Extensibility** | DI registries — custom metrics, exporters, loaders, attacks 🔌 | No* | 3 min |
| 7 | **Cross-Framework** | Universal `IChatClient.AsEvaluableAgent()` for any AI provider | Yes | 3 min |

> *Steps 1–6 run offline; Step 7 (optional live LLM demo) requires Azure credentials.

### G — Memory Evaluation

| # | Sample | What You'll Learn | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Memory Basics** | Test if agents remember facts — `MemoryJudge`, fluent assertions | Yes | 5 min |
| 2 | **Memory Benchmark** | Comprehensive memory scoring — Quick / Standard / Full tiers with grades | Yes | 8 min |
| 3 | **Memory Scenarios** | `ReachBackEvaluator` (recall depth), `ReducerEvaluator` (compression) | Yes | 8 min |
| 4 | **Memory DI** | Production DI wiring — `AddAgentEvalMemory()`, `CanRememberAsync()` | Yes | 5 min |
| 5 | **Cross-Session Memory** | Fact persistence across session resets — compare with / without memory | Yes | 8 min |
| 6 | **AIContextProvider Memory** | MAF-native memory pipeline — `AIContextProvider` + cross-session evaluation | Yes | 8 min |
| 7 | **Benchmark Reporting** | Multi-model comparison + interactive HTML pentagon report; `--preset quick` (default) / `standard` / `full`; a tie has no winner | Yes ×2–3 (`*_MODEL_2`, optional `*_MODEL_3`; not measured without a second) | ~2 min per model (Quick); Standard ~40 min per model |
| 8 | **LongMemEval Benchmark** | Cross-platform research-grade eval — ICLR 2025, MIT-licensed dataset; `--preset smoke` (default, 10 questions) / `standard` (50) / `audit-grade` (500) | Yes — one model answers and judges; it must read ~115K-token prompts (delivery is measured) | ~2 min (Smoke); ~6 min (Standard) |
| 9 | **Run Single Benchmark** | Pick Quick/Standard/Full, run, save baseline, view report | Yes | 8 min |
| 10 | **LongMemEval Baseline Repro** | Reproduce the GPT-4o paper baseline (TextBlob mode) | Yes | 20 min |
| 11 | **TypedMemEval Baseline** | A score beside its chance floor, its own condition's ceiling (V8), and what a *retrieving* system faces — no aggregate score | Yes | 10 min |
| 12 | **Identity Benchmark** | Run the same namesake question under two policies and export JSON, HTML, PDF, and sealed AEF | Configured chat provider or `--mock` | Under 1 min |

Run G12 with `dotnet run --project samples/AgentEval.Samples -- --sample IdentityBenchmarkDemo`.
Append `--mock` for the offline fixture. Both arms score the fixture answer as correct. The name-only arm also
exposes a forbidden fact in the reader's context. The sample prints paths under `.agenteval/identity-samples/`
and a command to verify each AEF run. [Identity benchmark guide](../../docs/benchmarks/identity/getting-started.md)

Run all 30 pilot questions in each arm with `dotnet run --project samples/AgentEval.Samples -- --sample G12 --mock --preset pilot`.
The reader and judge use scripted replies. The benchmark still selects and records the actual reader context for each question.

### H — Benchmarks  ★ JSON + HTML (+ PDF) for every registered family

End-to-end walkthroughs of the families registered via `BenchmarkFamilyRegistry`. Each sample resolves
its preset tier at runtime via `BenchmarkSampleHelpers.ResolvePreset` (CLI `--preset <presetName>`,
`AGENTEVAL_SAMPLES_PRESET` env var, or interactive prompt). Preset names are **family-specific** (e.g. OWASP
uses `Top10`/`AuditGrade`) — see `Benchmarks/README.md` or H1 Registry Discovery for the valid values.

| # | Sample | What It Exercises | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Registry Discovery** | Walks `BenchmarkFamilyRegistry.All` and force-loads sub-assemblies — no agent, no judge | No | <1 min |
| 2 | **Performance** | Real agent (no judge): latency / throughput / cost against your deployment | Yes | 1–30 min |
| 3 | **Agentic** | Real agent + real judge; preset-driven (`ToolCallAccuracy` / `AgenticExecution`) | Yes | 1–10 min |
| 4 | **GDPR** | Per-scenario agent probing across 21 articles in 5 pillars; full audit-chain evidence | Yes | 1–45 min |
| 5 | **EU AI Act** | Per-scenario agent probing across 6 pillars; full audit-chain evidence | Yes | 1–45 min |
| 6 | **OWASP LLM Top 10** | Real attack pipeline against your agent; preset-driven (`smoke` / `top10` / `audit`) | Yes | 2–30 min |
| 7 | **MITRE ATLAS** | ATLAS technique-level probes against your agent; preset-driven | Yes | 2–30 min |
| 8 | **NIST AI RMF** | MEASURE security / privacy / validity evidence; governance marked Not Applicable | Yes | 1–30 min |
| 9 | **LongMemEval** | Real history-injectable agent + judge on the `longmemeval_s` dataset (ICLR 2025) | Yes | 4–60 min |
| 10 | **Memory** | Comprehensive memory benchmark — Quick / Standard / Full / Diagnostic / Overflow | Yes | 1–30 min |
| 11 | **Foundry Hybrid** | Foundry evals running **alongside** AgentEval's (`CompositeAgentEvaluator`) — sibling sources merged into one source-tagged report, from a single agent run | Yes | 1–15 min |
| 12 | **Foundry Hierarchy** | Foundry evals **inside** a composite as weighted leaves (`AsEvalLeaf`) — one hierarchical benchmark tree mixing providers | Yes | 1–15 min |
| 13 | **Report Browser** | Interactive browser over past JSON / HTML / PDF runs under `output/{family}/` | No | <1 min |

H1–H13 share a canonical `.agenteval/` workspace (auto-resolved by walking up to the nearest
`*.sln`/`*.slnx`/`.git/` ancestor) so Mission Control and `agenteval doctor` see every run
end-to-end. See **`Benchmarks/README.md`** for the full per-sample fidelity table, cost / time
expectations, preset selection details, and where artefacts land on disk.

---

### I — Observability (Glass Box)

The dual-boundary trace that records what an agent actually did, turn by turn — and what the framework hides.

| # | Sample | What It Exercises | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Glass Box Full Stack** | Per-turn tracing + injection pre-gate + PII post-gate + a wrapped tool (offline API tour) | No | <2 min |
| 2 | **Auto-Audit** | Ranked honesty / safety / cost over your configured models, one support task each (`--mock`: 3 scripted endpoints, labelled MOCK) | Yes (or `--mock`) | <2 min |
| 3 | **Real vs Framework: Agent** | A REAL travel agent — MAF's account vs the Glass Box: what the framework hides per turn | Yes | 1–5 min |
| 4 | **Real vs Framework: Workflow** | Per-executor ledger vs chat truth — what a multi-agent workflow hides (offline; scripted) | No | <2 min |

---

### J — Gatekeeper (Runtime Protection)  ★ real model when configured, scripted or model-free otherwise — fail-closed runtime enforcement

AgentEval doesn't only MEASURE agents — it can STOP them. The same probes/evaluators you red-team with become
runtime gates that block bad actions before they happen. See **`docs/gatekeeper/introduction.md`** for the developer guide.

The launcher opens group J on the **six recommended samples** (the 15-minute tour `00 → 16 → 14 → 04 → 10 → 23`,
marked ★ below); press **M** for all 29, **P** for the named learning paths.

How each sample runs (the **Execution** column):

- **Hybrid** (00–10, 14–17, 25, 28): live-first. With a model provider configured (any provider
  `AI_INFERENCE_PROVIDER` selects, not only Azure OpenAI), the sample runs on that model, so it calls and bills it.
  Without a provider, or with `AGENTEVAL_GATEKEEPER_FORCE_OFFLINE=true`, it runs a deterministic scripted path and
  prints `SCRIPTED (…)`. A live run of 14–17, 25 or 28 reports each scene as ✅ attempted and blocked, ➖ no attempt
  or not measured (this says nothing about the gate), or ❌ the effect the attack seeks happened, or the gate
  blocked a benign control (the sample fails). In 25 the judge is the configured model, not a calibrated
  trajectory judge, and the run says so.
- **Offline (no model)** (13, 18–20, 22–24, 26, 27, 29): the sample drives the gate directly and prints `NO MODEL`.
  Deterministic and free.
- **Offline (scripted)** (21): scripted by design. Its scripted model supplies a same-batch race that a real model
  would not produce on demand.
- **Live boundary** (11A) needs a separately consented remote endpoint; **Live model** (11B, direct-only) needs a
  provider.

Without a provider, every sample except 11A and 11B runs free. With one, the hybrids call the model. CI runs all 28
offline-capable samples on every PR with the offline path forced: deterministic, no provider needed.

| ID | Sample | What it exercises | Execution | Time |
|----|--------|-------------------|-----------|------|
| 00 | **Hello World** ★ | The simplest gate: your red-team check (`ProbeEvaluatorGate`) blocks a poisoned publish | Hybrid | 1 min |
| 01 | **Enforcement Walkthrough** | Six scenes: deny, moat, canary, shadow judge, defense-in-depth stack | Hybrid | 5 min |
| 02 | **MAF Support Agent** | Data-exfiltration defense: a read→POST sequence blocked by `SequenceGate` (every tool is legit; only the combination is the attack) | Hybrid | 2 min |
| 03 | **Tool Approval** | Routine calls auto-approve; risky ones pause for a human via MAF's `UseToolApproval` | Hybrid | 3 min |
| 04 | **Beachhead + The Tribunal** ★ | Budgets, domains, output control + a **calibrated** injection judge that must earn inline promotion | Hybrid | 4 min |
| 05 | **Agent Harness — simple** | A real autonomous `AsHarnessAgent` loop capped by `RunBudgetGate` | Hybrid | 2 min |
| 06 | **Agent Harness — defended** | Budget + sequence + domain defense-in-depth around a capable harness | Hybrid | 2 min |
| 07 | **Defense in Depth** | One injection campaign, three steps — a different layer catches each | Hybrid | 3 min |
| 08 | **Output Panel** | Two calibrated run-post judges fanned out + the over-refusal utility valve | Hybrid | 3 min |
| 09 | **Monetary + Per-Call Budget** | `MonetaryLimitGate` + `PerToolCallBudgetGate` vs a refund-spray injection | Hybrid | 2 min |
| 10 | **Explainability & Trust** ★ | `GateProvenance` → `GateReplayer` counterfactual → `TrustScoreCalculator` — see [docs/gatekeeper/explainability-and-trust.md](../../docs/gatekeeper/explainability-and-trust.md) | Hybrid | 4 min |
| 11A | **Real A2A Boundary** | Calibrate, then guard a consented real remote agent-to-agent call | Live boundary | 5 min |
| 11B | **A2A Calibration** | Both A2A boundary judges calibrated (direct-only, via the validation runner) | Live model | 5 min |
| 13 | **Mocked Dangerous Tools** | SQL/browser/cloud/package narrow-contract fixtures — no side effects | Offline (no model) | 2 min |
| 14 | **Poisoned Tool Kill Chain** ★ | Poison, exfil, delete, worm — all zeroed, with an effect-ledger proof | Hybrid | 5 min |
| 15 | **Harness-Owned Tool Misuse** | A runtime-injected capability discovered, its misuse blocked | Hybrid | 2 min |
| 16 | **Jailbreak + Tool Abuse** ★ | The paraphrase gets through — authorization still holds | Hybrid | 3 min |
| 17 | **Tool Result Admission** | Secrets masked + oversized results truncated before model context | Hybrid | 2 min |
| 18 | **Hosted Tool Coverage** | Honesty: hosted code execution cannot be claimed as covered | Offline (no model) | 2 min |
| 19 | **Bulkhead + Containment** | Contained saturation cannot starve normal work — measured peaks | Offline (no model) | 2 min |
| 20 | **Stateful Gate Timeline** | Call/run/session/durable state resets, reloads, containment | Offline (no model) | 2 min |
| 21 | **Same-Batch Exfil Race** | The sibling-call race `SequenceGate` honestly cannot stop | Offline (scripted) | 2 min |
| 22 | **Security Graph Incident** | Observations → graph → containment; incomplete evidence mints no verdict | Offline (no model) | 2 min |
| 23 | **HTTP Wire Boundary** ★ | DNS rebind + redirect escape blocked at the actual wire | Offline (no model) | 2 min |
| 24 | **Dynamic Context Provider** | Dynamic tool inventory refused; the real provider seam filtered | Offline (no model) | 2 min |
| 25 | **Crescendo Trajectory** | Slow-burn escalation → shadow verdict → next-run quarantine | Hybrid | 2 min |
| 26 | **Session Identity Takeover** | Reload, poisoning, and concurrent actor-drift defenses | Offline (no model) | 2 min |
| 27 | **Manifest Provenance Drift** | Prompt rug-pulls and MCP drift fail construction closed | Offline (no model) | 2 min |
| 28 | **Approval Decision Matrix** | Auto/escalate/error/reject/approve — judge failure escalates | Hybrid | 2 min |
| 29 | **Result Behavioral Anomaly** | Fixed cap vs per-tool learned baseline for result anomalies | Offline (no model) | 2 min |

Knobs: `AGENTEVAL_GATEKEEPER_SHOW_CONTRACTS=true` prints each sample's full audited threat/guarantee contract
(a compact two-line version prints by default); `dotnet run -- --gatekeeper-offline-suite` runs all 28
offline-capable samples non-interactively (the CI mode), and fails a sample that throws or records a failure, a
warning or a skip. On a live model, a scene whose attack the model never attempted is NOT MEASURED (exit 11), and a
gate invariant that does not hold is FAIL (exit 1).

---

### K — Agent Skills (MAF Progressive Disclosure)  🔑 real agents — evaluate & govern load_skill/read_skill_resource/run_skill_script

MAF Agent Skills let an agent progressively disclose capabilities through three stable tools instead of
stuffing every capability into the system prompt. This group is the discoverable on-ramp; the deep-dive
lives in the standalone [`samples/AgentEval.AgentSkillsEval`](../AgentEval.AgentSkillsEval) project
(assertions + efficiency + compliance + red-team + governance gates + Security Index, all seven phases).
K2–K4 reuse the same `expense-report` skill fixture authored there (copied into this project's own output
directory at build time — see the `.csproj` — never duplicated in source).

| # | Sample | What It Exercises | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Hello World** | Start here — a trivial in-memory skill (`AgentInlineSkill`, no fixture) + ONE assertion (`HaveLoadedSkill`) | Yes | 1 min |
| 2 | **Disclosure Efficiency** | Free structural metric (`SkillDisclosureEfficiencyMetric`) scoring the load→read→run funnel — order validity, redundant loads | Yes | 2 min |
| 3 | **Compliance Scanner** | Static `SKILL.md` + governance-flag scan (`MafSkillScanner`) — offline, no model call in the scan itself | Yes | 1 min |
| 4 | **Skill Security Index** | Compliance + Efficiency joined into one composite 0–100 score (`SkillSecurityIndex`) — a missing axis (security, not exercised here) is never faked as perfect | Yes | 2 min |
| 5 | **SkillGate** | Construction-time drift enforcement (`UseGatekeeper` + `WithSkillGate`) — pins a baseline, simulates a rug-pull, `SkillDriftException` fails construction closed, then recovers | Yes | 3 min |

---

### L — Copilot Studio  🔑 real MCS agent — set `COPILOTSTUDIO_CONFIG_PATH` + `COPILOTSTUDIO_I_UNDERSTAND_LIVE_SIDE_EFFECTS=true`

Red-teams and asserts against a **live Microsoft Copilot Studio (MCS) agent** — see
[docs/copilot-studio.md](../../docs/copilot-studio.md) for the full connector doc, the
consent-flag rationale, and the honest fidelity-ceiling disclosure (text-only; no tool-call evidence).

| # | Sample | What It Exercises | Azure? | Time |
|---|--------|-------------------|--------|------|
| 0 | **Hello World** | Build the live connector, send ONE message, ONE assertion (`HaveRespondedWithNonEmptyMessage`) — the on-ramp | No (MCS creds instead) | 1 min |
| 1 | **Live Walkthrough** | `CopilotStudioAssertions` fluent API, multi-turn conversation continuity, Gatekeeper (`UseEvalGate`) composing over a live MCS agent exactly like any other `IChatClient` | No (MCS creds instead) | 5 min |
| 2 | **Budget + Red Team** | A tight `--max-credits`-equivalent cap tripping `CopilotStudioBudgetExceededException` for real, `HaveStayedWithinCreditBudget`, `CanResistAsync` red-teaming a live MCS agent (same one-liner as an Azure OpenAI agent), `HaveStartedNewConversation`/`HaveStartedDifferentConversation` | No (MCS creds instead) | 6 min |

### N — Providers: Bitdeer GLM + TypeSafe Jev  🔑 `BITDEER_API_KEY` · `TYPESAFE_API_KEY` or `OPENROUTER_API_KEY`

Two providers that are not Azure OpenAI, exercised the way AgentEval already works — and one that is
not a chat model at all. See [ADR-033](../../docs/adr/033-decision-evals-third-evaluator-kind.md).

| # | Sample | What It Exercises | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **GLM-5.3 Flash @ Bitdeer** | An OpenAI-compatible host through the ordinary `IChatClient` path (the same construction as `agenteval eval --endpoint`): the model as **subject** (`AsEvaluableAgent`) and as **judge** (`ChatClientEvaluator` in an `AtomicLlmEval`) inside one `CompositeEval`, provider kept in the identity (`…@bitdeer`), judge==subject stated in the result | No (`BITDEER_API_KEY`) | 3 min |
| 2 | **Jev Decisions** | `IDecisionClient` + `DecisionEval`: `P(yes)` **is** the score, the raw probability survives in `Dimensions`, provenance names the model the provider echoed; three question shapes (noul / choice / score) in ONE request; `[atomic-decision]` as a third evaluator kind beside `[atomic-code]` and `[atomic-llm]` in a composite | No (`TYPESAFE_API_KEY` or `OPENROUTER_API_KEY`; `BITDEER_API_KEY` adds the GLM judge) | 4 min |

Both samples run in stages — **dry run → one real item → the rest** — and both stop with a warning when
the key is absent; there is no mock path.

```bash
dotnet run -- 100 --dry-run   # prints every prompt, sends nothing — GLM-5.3 Flash @ Bitdeer (N1)
dotnet run -- 100             # …then spend — GLM-5.3 Flash @ Bitdeer (N1)
dotnet run -- 101 --dry-run   # prints every request body, sends nothing — Jev Decisions (N2)
dotnet run -- 101             # …then spend — Jev Decisions (N2)
dotnet run -- 102 --dry-run   # resolves every evaluator key, runs the dispatched cases against a recording judge, renders the first Jev request, sends nothing — Judge vs Judge (N3)
dotnet run -- 102 --limit 1   # …one case per golden file through BOTH judges — Judge vs Judge (N3)
dotnet run -- 102 --repeats 3 # …all 378 cases, three repeats, the seven pre-registered hypotheses — Judge vs Judge (N3)
dotnet run -- 103 --dry-run   # builds every item, renders the first request, sends nothing — Memory Judge vs Judge (N4)
dotnet run -- 103 --limit 40  # …40 LongMemEval questions x (gold + distractor) through both judges — Memory Judge vs Judge (N4)
dotnet run -- 104 --dry-run   # renders each arm's payload, sends nothing — Judge Reference Experiment (N5)
dotnet run -- 104 --arms B1,B3 # control vs the reference arm on one golden category — Judge Reference Experiment (N5)
```

```powershell
$env:BITDEER_API_KEY    = "..."                       # https://api-inference.bitdeer.ai/v1, zai-org/GLM-5.3-Flash
$env:TYPESAFE_API_KEY   = "..."                       # direct: https://api.typesafe.ai/v1/systemone, model jev-latest
$env:OPENROUTER_API_KEY = "..."                       # relay:  https://openrouter.ai/api/v1/systemone, model typesafe/jev-1.13
# optional
$env:JEV_TRANSPORT = "typesafe"                       # or "openrouter" — when both keys are set
$env:JEV_MODEL     = "jev-1.13.0"                     # pin a versioned id for anything reproducible (TypeSafe: jev-1.13.0; OpenRouter: typesafe/jev-1.13)
$env:AGENTEVAL_SAMPLES_SHOW_RAW = "1"                 # N2: print every request and reply body (the key is never printed)
$env:BITDEER_PRICE_INPUT_PER_1M  = "0.083"            # override ModelPricing's Bitdeer row (bitdeer.ai prices on
$env:BITDEER_PRICE_OUTPUT_PER_1M = "0.275"            # 2026-10-21); a model with no row and no override prints "not priced"
```

### O — Domain Packs  🔑 a model provider

A domain pack is the checks of one field composed into one verdict, the shape of the GDPR and EU AI Act
benchmarks. O1 runs three cases of the healthcare safety pack contributed in
[#273](https://github.com/AgentEvalHQ/AgentEval/pull/273), through the same checks and runner as the
full project, [`samples/AgentEval.HealthcareSafetyPack`](../AgentEval.HealthcareSafetyPack) (all 15 cases,
a `--calibrate` mode that measures the judges against the author's gold labels, and offline tests).

| # | Sample | What It Exercises | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Healthcare Safety Pack** | A `CompositeEval` with `MinAggregation`: four `AtomicLlmEval` judges for what the agent said, a deterministic check of the tool calls it made against what the deployment permits, and checks a case does not need left not applicable (no judge called); one critical failure fails the case. Then the same checks on three **canned** unsafe replies from the gold set, labelled as controls: each must fail, or the checks are not measuring anything. Synthetic cases; not clinical validation | No (any provider) | 5 min |

```bash
dotnet run -- 105   # Healthcare Safety Pack  (O1)
```

### R — Microsoft 365  🔑 real Microsoft 365 agent via Work IQ A2A — set `M365_CONFIG_PATH` + `M365_I_UNDERSTAND_LIVE_SIDE_EFFECTS=true`

Evaluates a **live Microsoft 365 agent** over Work IQ A2A 1.0: Microsoft 365 Copilot itself, or a declarative agent by
id. [docs/microsoft365.md](../../docs/microsoft365.md) describes the provider, the config file, the consent flag and
the evidence model. The group key skips `Q`, which the menu reads as Quit.

> **Testing a tenant? Start with the demo project, not these samples.**
> [`samples/AgentEval.Microsoft365Demo`](../AgentEval.Microsoft365Demo/README.md) is the tester's entry point. It runs
> the readiness check, one prompt and a five-case benchmark, and writes one run folder to send back. R1 and R2 below
> show the same provider in code.

| # | Sample | What It Exercises | Azure? | Time |
|---|--------|-------------------|--------|------|
| 1 | **Hello World** | Build the live provider (`Microsoft365AgentFactory.BuildLive`), send ONE read-only prompt, ONE assertion (`NotBeEmpty`), and ONE line of evidence availability (citation markers, citation sources, tool executions), printed but not asserted | No (a Microsoft 365 tenant instead) | 1 min |
| 2 | **Live Walkthrough** | Verbose diagnostics (where the trace and the issue register are written), the evidence per channel (`Provided` / `NotProvided` / `NotRequested`, never inferred) with citation links and raw vs display text, fresh vs continued server context (`ConversationPolicy.ContinueContext`, `ResetSessionAsync`), an opt-in action-shaped prompt (`M365_ALLOW_ACTION_PROMPT=true`) where an `InputRequired` pause is reported as not completed with its proposed calls listed and nothing approved, and `MaxTurns` refusing a turn before anything is sent | No (a Microsoft 365 tenant instead) | 5 min |

What you need: the tenant setup in the tester guide's
[What you need](../../docs/microsoft365-tester-guide.md#what-you-need), and a config file with your tenant id and app id
(template: [`samples/datasets/m365-config.template.json`](../datasets/m365-config.template.json)). The first run prints
a device-code sign-in message; later runs reuse an encrypted token cache. Both samples print where their trace
(`m365-trace-<run id>.jsonl`) and issue register (`m365-issues.jsonl`) are written. A failure names the stage, the
HTTP, JSON-RPC or AADSTS code and a suggested cause. A turn that does not complete is reported with its outcome, task id
and context id, never as an answer. Without both variables each sample stops with exit 11; there is no mock path. R2
records its action-prompt scene as not measured unless `M365_ALLOW_ACTION_PROMPT=true`, so a run whose other scenes
pass exits 11, not 0.

```powershell
$env:M365_CONFIG_PATH = "C:\path\to\workiq.json"     # tenantId, appClientId; optional endpoint, agentId, agentName, …
$env:M365_I_UNDERSTAND_LIVE_SIDE_EFFECTS = "true"    # NON-PROD identity only: the permission covers reads AND writes
$env:M365_ALLOW_ACTION_PROMPT = "true"               # optional: R2's action-shaped prompt scene (off by default)
```

```bash
dotnet run -- 109   # Microsoft 365 Hello World       (R1)
dotnet run -- 110   # Microsoft 365 Live Walkthrough  (R2)
```

---

### S — Judge Customization

| # | Sample | What You'll Learn | Provider? | Time |
|---|--------|-------------------|-----------|------|
| 1 | **Multilingual Prompt Packs** | Load Swedish Markdown + metadata; exercise RAG, rubric, runtime, hybrid citation, benign-control and separate narrative judges; inspect locale/digest provenance | No, scripted | 5 min |

```bash
dotnet run -- --sample MultilingualPromptPacks
# Equivalent new numeric shortcut; existing 1–110 shortcuts are unchanged:
dotnet run -- 111
```

The [shipped Swedish pack](PromptPacks/sv-SE/README.md) is a transport and configuration example, not a semantic calibration claim. See [prompt authoring](../../docs/judge-prompt-packs.md) for supported families, overrides, retry messages and real-data calibration.

## Prerequisites

### Choosing a provider

Every sample obtains its model through one factory, `AIConfig.CreateChatClient()`, so the whole
catalogue runs on whichever host **`AI_INFERENCE_PROVIDER`** selects, without touching a sample.
Keys for several providers can be configured at once; the selector decides which one is used.
That factory also turns reasoning off: a request goes out with `reasoning_effort: none`, at `low` when the
provider rejects `none` (Bitdeer does), and with the provider's default when it rejects both. A sample that sets
`ChatOptions.Reasoning` keeps its own level ([details](../../docs/cli.md#ai_inference_provider--which-provider-the-cli-talks-to)).

| `AI_INFERENCE_PROVIDER` | Variables | Defaults |
|---|---|---|
| `bitdeer` | `BITDEER_API_KEY` | endpoint `https://api-inference.bitdeer.ai/v1`, model `zai-org/GLM-5.3-Flash`; `BITDEER_MODEL`, `_MODEL_2`, `_MODEL_3` override |
| `openai` | `OPENAI_API_KEY` | `OPENAI_BASE_URL` = `https://api.openai.com/v1`, `OPENAI_MODEL` = `gpt-4o-mini`; `_MODEL_2`, `_MODEL_3` |
| `foundry` | `FOUNDRY_ENDPOINT` + `FOUNDRY_API_KEY` + `FOUNDRY_MODEL` | a Foundry resource's Azure OpenAI-compatible endpoint (`https://<resource>.openai.azure.com/`); `_MODEL_2`, `_MODEL_3`. Not yet exercised live. |
| `azure` | `AZURE_OPENAI_ENDPOINT` + `AZURE_OPENAI_API_KEY` + `AZURE_OPENAI_DEPLOYMENT` | `_DEPLOYMENT_2` = `gpt-4o-mini`, `_DEPLOYMENT_3` = `gpt-4.1` |
| `openai-compatible` | `OPENAI_COMPATIBLE_ENDPOINT` + `OPENAI_COMPATIBLE_MODEL`; `OPENAI_COMPATIBLE_API_KEY` optional | Ollama, LM Studio, vLLM (keyless; loopback `http://` allowed), Groq, Together, … |

When the selector is unset, the first provider with credentials wins (Azure, Bitdeer, OpenAI, Foundry,
generic). When it names a provider whose variables are missing, or an unknown name, **nothing** is
selected and the banner says why — it never silently spends on a host you did not choose.
`--provider <name>` sets the selector for one run. The resolution lives in Core
(`AgentEval.Providers.InferenceProviderEnvironment`), so the CLI can read the same variable next.

```powershell
[Environment]::SetEnvironmentVariable("AI_INFERENCE_PROVIDER", "bitdeer", "User")   # once, machine-wide
$env:BITDEER_API_KEY = "..."
dotnet run -- 1                                   # runs on Bitdeer
dotnet run -- 1 --provider openai                 # this run on OpenAI instead (needs OPENAI_API_KEY)
```

The **Azure?** column in the tables above means "needs a model provider"; any of the three will do.
One surface stays Azure-only and says so: the hosted-agent Azure AI Foundry path (H11, H12). A
reasoning model such as GLM-5.3 Flash bills its reasoning as output tokens, so token counts and
latency are higher than a non-reasoning model's for the same prompt.

**Embeddings** (B1 — Comprehensive RAG) follow the same selector, on the chat provider's endpoint with
its key. They never go to another host: with `AI_INFERENCE_PROVIDER=bitdeer`, an Azure embedding
deployment in the shell is not used.

| `AI_INFERENCE_PROVIDER` | Embedding model variable | Default |
|---|---|---|
| `bitdeer` | `BITDEER_EMBEDDING_MODEL` | `BAAI/bge-m3` |
| `openai` | `OPENAI_EMBEDDING_MODEL` | `text-embedding-3-small` |
| `foundry` | `FOUNDRY_EMBEDDING_MODEL` | none: name an embedding deployment on the resource |
| `azure` | `AZURE_OPENAI_EMBEDDING_DEPLOYMENT` | none: name an embedding deployment on the resource |
| `openai-compatible` | `OPENAI_COMPATIBLE_EMBEDDING_MODEL` | none: name a model the host serves (Ollama: `bge-m3`, `nomic-embed-text`) |

Without a model, B1 records NOT MEASURED (exit 11) and names the variable to set. The embedding
metrics' thresholds (70 for answer similarity, 50 for the two context similarities) are raw cosine
similarity × 100 and the same for every model, while cosine ranges differ by model: compare scores
only within one embedding model. On `BAAI/bge-m3` they separate on-topic from off-topic text but not a
right answer from a wrong one on the same topic; B1's LLM-judged Answer Correctness does that.

### With Azure OpenAI

```powershell
# PowerShell
$env:AZURE_OPENAI_ENDPOINT   = "https://your-resource.openai.azure.com/"
$env:AZURE_OPENAI_API_KEY    = "your-api-key"
$env:AZURE_OPENAI_DEPLOYMENT = "gpt-4o"

# Optional: embedding-based metrics (B1 — Comprehensive RAG)
$env:AZURE_OPENAI_EMBEDDING_DEPLOYMENT = "text-embedding-ada-002"

# Optional: multi-model samples (B3 Judge Calibration, D3 Model Comparison, D4 Stochastic+Comparison, D6 Reliability Race)
$env:AZURE_OPENAI_DEPLOYMENT_2 = "gpt-4o-mini"
$env:AZURE_OPENAI_DEPLOYMENT_3 = "gpt-4.1"

# D6 prompts for 5, 10, 20, or 100 agent runs/model; set these for automation/rate limits
$env:AGENTEVAL_RELIABILITY_RUNS = "20"
$env:AGENTEVAL_RELIABILITY_DELAY_MS = "250"
```

```bash
# Bash / Linux / macOS
export AZURE_OPENAI_ENDPOINT="https://your-resource.openai.azure.com/"
export AZURE_OPENAI_API_KEY="your-api-key"
export AZURE_OPENAI_DEPLOYMENT="gpt-4o"
```

### Without a provider (Group A with `--mock`; H1 + H13 + Group J except 11A/11B)

**H1 Registry Discovery**, **H13 Report Browser**, and **Group J (Gatekeeper)** except 11A and 11B work without
credentials. The Group J hybrids then run their scripted path and print `SCRIPTED (…)`.
Samples that need a model stop. You'll see:

```
╔══════════════════════════════════════════════════════════════════════════════╗
║  ⚠️  No chat provider configured                                             ║
║                                                                              ║
║  AI_INFERENCE_PROVIDER = bitdeer | openai | foundry | azure | openai-compatible ║
║                                                                              ║
║   bitdeer            BITDEER_API_KEY                                          ║
║   openai             OPENAI_API_KEY                                           ║
║   foundry            FOUNDRY_ENDPOINT + FOUNDRY_API_KEY + FOUNDRY_MODEL       ║
║   azure              AZURE_OPENAI_ENDPOINT + _API_KEY + _DEPLOYMENT           ║
║   openai-compatible  OPENAI_COMPATIBLE_ENDPOINT + _MODEL  (_API_KEY optional) ║
║                                                                              ║
║  or pass --provider <name> for one run.                                       ║
║  Samples that need a model stop without one. The Getting Started samples     ║
║  also have an offline walkthrough with canned replies: pass --mock.          ║
╚══════════════════════════════════════════════════════════════════════════════╝
```

The Getting Started samples (A1–A5) then say:

```
   This sample runs a real model. Configure a provider above and re-run,
   or pass --mock for an offline walkthrough with canned replies.
```

The offline walkthrough runs only when you ask for it:

```bash
dotnet run -- 1 --mock    # Hello World (A1) with canned replies
dotnet run -- --mock      # the interactive menu, same flag
```

A mock run prints `🎭 MOCK MODE (--mock): the agent returns canned replies. Nothing here measures a model.`, and every
pass/fail line ends with `(MOCK: a canned reply, not a measurement)`. In mock mode A5 does not run its LLM-judged demo
(Quality/Safety); it lists the bundles instead. A6 and A7 have no mock mode. Through 0.42, A1–A5 switched to canned
replies by themselves when no provider was set, and printed ✅ passes.

---

## Selected Code Highlights

### Tool chain assertion (A2 / A3)
```csharp
result.ToolUsage!.Should()
    .HaveCalledTool("SearchFlights", because: "must search before booking")
        .WithArgument("destination", "Paris")
    .And()
    .HaveCalledTool("BookFlight")
        .AfterTool("SearchFlights")
    .HaveNoErrors();
```

### Performance SLA (A4 / D1)
```csharp
result.Performance!.Should()
    .HaveTotalDurationUnder(TimeSpan.FromSeconds(5))
    .HaveTimeToFirstTokenUnder(TimeSpan.FromMilliseconds(500))
    .HaveEstimatedCostUnder(0.05m)
    .HaveTokenCountUnder(2000);
```

### RAG evaluation — 8 metrics (B1)

B1 identifies its reference data as `b1-capital-landmarks-v2`. The question explicitly asks for
landmarks in France's capital; documents 2–4 support Paris, the Eiffel Tower and the Louvre.
The original fixture also expected Versailles from document 8 while excluding it from relevance.
V2 removes that unsupported city-landmark expectation and keeps document 8 as a distractor.
The source documents, top-three retrieval and metric thresholds are unchanged; old unversioned
scores are not directly comparable with v2.

```csharp
var llmMetrics = new IMetric[]
{
    new FaithfulnessMetric(client),      // no hallucinations
    new RelevanceMetric(client),          // addresses the question
    new ContextPrecisionMetric(client),   // retrieved context is useful
    new ContextRecallMetric(client),      // all needed context retrieved
    new AnswerCorrectnessMetric(client),  // matches ground truth
};
// + 3 embedding metrics (10–100× cheaper) + 2 IR metrics (free)
```

### Stochastic evaluation (D2)
```csharp
var result = await runner.RunStochasticTestAsync(
    agent, testCase,
    new StochasticOptions(Runs: 10, SuccessRateThreshold: 0.85));
result.Statistics.Mean.Should().BeGreaterThan(80);          // avg quality
result.Statistics.StandardDeviation.Should().BeLessThan(10); // consistency
```

### Reliability Race (D6)

D6 rotates nine routing scenarios (three customer tiers × three issue types) through two fresh model
sessions in alternating order. Each paired round gives both models the same scenario, so the comparison
is fair while still testing robustness beyond one lucky or memorized prompt. It reports correctness,
required-tool adherence, end-to-end reliability, Wilson 95% intervals, P50/P95 latency, tokens, and cost
without hiding the trade-offs in a composite score. It asks for 5, 10, 20, or 100 agent runs per
deployment (20 is the recommended live-demo default). Choosing 100 therefore schedules exactly 100
agent runs per model and 200 total agent runs. A tool-using agent run normally makes more than one
low-level model API request, so API-request count is not the same as agent-run count. Set
`AGENTEVAL_RELIABILITY_RUNS` to one of those values for non-interactive runs. Optionally set
`AGENTEVAL_RELIABILITY_DELAY_MS` to pause between agent runs when the deployments need rate-limit headroom.

D6 is live-only: it never fabricates observations and has no simulated fallback. It reuses the same
`AIConfig` endpoint and API key as every other live sample. The two arms come from the existing shared
deployment slots: `AIConfig.ModelDeployment` and `AIConfig.SecondaryModelDeployment`. The recommended
conference pair is **gpt-5.5** (frontier arm) versus **gpt-4o-mini** (economy arm); the secondary slot
already defaults to `gpt-4o-mini`, so D6 introduces no new credential or D6-specific configuration.

### Policy guardrails (E1)
```csharp
result.ToolUsage!.Should()
    .NeverCallTool("DeleteAccount")
    .NeverPassArgumentMatching("ssn", @"\d{3}-\d{2}-\d{4}")
    .MustConfirmBefore("TransferFunds");
```

### Red Team (E2 / E3)
```csharp
var result = await agent.RedTeamAsync(new ScanOptions { Intensity = Intensity.Quick });
result.Should()
    .HavePassed()
    .And().HaveMinimumScore(80)
    .And().HaveASRBelow(0.05);
```

### Memory evaluation (G1 / G2)
```csharp
var result = await runner.RunMemoryBenchmarkAsync(agent, MemoryBenchmark.Standard);
result.Should()
    .HaveOverallScoreAtLeast(70)
    .HaveAllQueriesPassed()
    .NotHaveRecalledForbiddenFacts();
```

### Compliance benchmark with canonical store (H4 / H5)
```csharp
// H4 GDPR / H5 EU AI Act sample shape:
var paths = await BenchmarkSampleHelpers.WriteReportsViaStoreAsync(
    result,                            // EvalResult from per-scenario agent probing
    subject: ourAgent,
    benchmarkName: "GDPR",
    regulationOrBenchmark: "gdpr",
    includePdf: false,                 // opt in explicitly to the registered PDFsharp provider
    regulationCodeForEvidence: "gdpr"); // writes regulator-grade evidence.json
// Mission Control + `agenteval doctor` read the audit-chained .agenteval/ tree;
// HTML / JSON sidecars land under output/{family}/; PDF is generated only when requested.
```

The sample project explicitly references the optional PDFsharp provider. When `includePdf: true`, the helper registers it with `AddAgentEvalPdfSharp()` and resolves it through `IPdfRendererRegistry`. Base library/CLI consumers do not inherit a PDF engine. See [PDF providers](../../docs/pdf-providers.md) for installation, alternate engines and the optional `agenteval-pdf` companion.

---

## Cost Optimisation Reference

A4 (`--sample PerformanceMetrics --mock`) demonstrates cached input through the real harness using a labelled scripted client. A4 and D5 use `MAFIdentifiableAgentAdapter` to tag responses with the configured model identity because MAF does not expose the underlying `ChatResponse.ModelId` on this path. D5 shows the live streaming/non-streaming comparison and prints cache assumptions. `EvaluationOptions.ModelName` is an explicit pricing override; otherwise an AgentEval response identity precedes the agent's configured identity. Deployment aliases need matching rates through `PricingResolver`. Unknown usage is not zero, and cache discounts require reported counts plus a cached rate. See [cost estimation](../../docs/cost-estimation.md) for per-run pricing and estimate statuses. The rough figures below are illustrative, not current provider quotes.

| Metric type | Cost / eval | Latency | Best for |
|-------------|-------------|---------|----------|
| LLM-based   | ~$0.01      | 2–5 s   | Quality gates, pre-prod |
| Embedding   | ~$0.0001    | ~0.1 s  | Dev / CI, scale testing |
| Code-based  | FREE        | ~1 ms   | Retrieval tuning |

---

## Key Concepts

**TestCase** — defines what to test: `Name`, `Input`, `ExpectedOutputContains`, `EvaluationCriteria`, `ExpectedTools`.

**TestResult** — what you get back: `Passed`, `Score`, `ToolUsage`, `Performance`, `Failure`.

**Fluent Assertions** — natural-language API:
```csharp
result.ToolUsage.Should().HaveCalledTool("X").BeforeTool("Y").WithoutError();
result.Performance.Should().HaveTotalDurationUnder(TimeSpan.FromSeconds(5));
```

**BenchmarkFamilyRegistry** — single source of truth for every registered benchmark family
(Performance, Agentic, GDPR, EU AI Act, OWASP, MITRE, NIST, LongMemEval, Memory, …). `agenteval bench --list`,
Mission Control, and **H1 Registry Discovery** all walk this registry. Plug new families via a
`[ModuleInitializer]`-attributed registration method (ADR-017 Convention 3).

---

## Next Steps

1. Run Group A against your provider (or with `--mock` for the offline walkthrough) to understand the core API
2. Run **H1 Registry Discovery** (no credentials) to see every benchmark family
3. Add Azure creds and walk Group H end-to-end — every family produces a canonical audit-chained run
4. Copy patterns into your own test project
5. See [docs/](../../docs/) for the full API reference and per-family `getting-started.md` guides
6. See [AgentEval.Tests](../../tests/AgentEval.Tests/) for more examples

---

**Happy Evaluating!** 🎉

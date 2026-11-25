# Indexed evidence query CLI (unpublished integration addition)

`agenteval evidence <verb>` calls the same bounded read-only Core query services as
Mission Control Studio. It does not initialize or scan an index, execute an agent,
write evidence, or infer authority from a directory. This additive surface is on
the local MC integration branch; the original unpublished 1.0 candidate and its
independent review/publication gates are unchanged.

| Verb | Selection |
|---|---|
| `sources` | One explicit inventory page |
| `results`, `metrics`, `spans`, `fields` | One page for exactly one source ID |
| `suite` | Verified content-free suite/run identity for one source |
| `result` | Verified result ID in one source, at explicit UTC view time |
| `requirements` | Exact subject ref/version, explicit sources and UTC view time |
| `checkpoints` | Explicit configured checkpoint descriptors |
| `checkpoint` | Configured checkpoint alias, explicit sources and UTC view time |

Supply `--index` as an absolute existing derived SQLite index path. Allowed AEF
roots are paired repeated `--root-id` and `--root-path` flags. Governance authority
is explicit: `--catalogue` is a JSON/YAML catalogue, `--policy` is a caller-owned
public trust policy, and each `--checkpoint-config` is closed JSON
`{"id":"alias","manifest":"absolute path","envelope":"optional absolute path"}`.
Absence of a policy trusts no signer. These files are bounded and contain no private
signing keys. Selectors are not silently ignored when used with the wrong verb.

Use `--source-id`, `--result-id`, `--subject`, `--version`, `--at` and
`--checkpoint-id` where applicable. `--page-size` defaults to 50 (maximum 500);
`--cursor` follows only the explicitly requested page, with no automatic traversal.
UTC view time is mandatory for result, requirements and checkpoint explanations.

For a captured UI selection, pair `--expect-instance` and `--expect-generation`.
The CLI checks the index revision before and after the query. Also pass
`--expect-catalogue` (exact catalogue source SHA-256), `--expect-policy` (semantic
trust-policy SHA-256), and `--expect-manifest` for a selected checkpoint. Finally,
`--expect-data` guards the detached report itself, including overlays that can
change without an index generation change. The shared `QueryReportJson.Digest`
uses domain `query-report-json/1`, ordinal sorted object keys and ordered arrays.
It is a client query guard, not AEF/JCS wire canonicalization or a signature.

Output is JSON `{state,code,data,index:{instanceId,generation}}`; `--json` chooses
compact output. A refusal has `data:null`. Exit 0 means the query was available or
empty, **not** that an evaluation or checkpoint passed. Usage/not-configured/limit
outcomes return 2; other refusals return 3. Inspect the typed report verdict.

## Exact tokens without shell expansion

For long commands or difficult quoting, save a bounded JSON arguments document:

```json
{"schemaVersion":"1","arguments":["--index=C:\\evidence\\derived.sqlite","--json"]}
```

Then run `agenteval evidence sources --arguments-file=<absolute JSON path>`, using
the shell's normal quoting for that single path. The array contains **flags only**,
not `agenteval`, `evidence` or the verb. No shell expands these strings. The file is
at most 4 MiB, at most 2048 strings of 65536 characters, with no nested arguments
files, response files or help actions. Other explicit query flags cannot be mixed
with `--arguments-file`. Treat this document like a command: it includes local
paths and source selectors. It is not a portable workspace or historical evidence
snapshot. Re-run only against the matching local CLI build and unchanged inputs.

Local validation on November 25: 17 CLI/surface checks passed on each of net8.0,
net9.0 and net10.0; the net10.0 selection with existing requirements and GraphQL
regressions passed 68 checks (102 distinct target/check pairs combined). Both CLI
targets built and executed a quoted-path arguments file, returning a typed missing
index refusal without creating storage. Existing build warnings remain. Restricted
Windows Event Log access initially prevented GraphQL checks; the local unsandboxed
rerun passed. No hosted run, API call, push or release was performed.

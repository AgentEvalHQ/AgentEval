# Comparison facts from native eval

`agenteval eval` captures per-case comparison facts before executing the dataset.
The native AEF writer records them in the existing version 1
`agenteval.comparison` extension. This does not change the AEF schema or corpus.

The grading-policy digest binds the applied evaluator configuration, threshold,
criteria, expected tools, trial protocol and implementation assembly bytes.
Stimulus identity separately binds the captured input, expected answer and context.
Subject identity, subject sampling settings and observed scores do not redefine the
grading policy. An implementation change conservatively changes its identity;
produce a baseline and candidate with the same binary when testing a prompt change.

The selected comparison unit is the case root, or the case rollup for repeated
trials. Criteria, assertions, metrics and individual trials retain their own
recorded facts without becoming duplicate selected observations. A rollup's
pass-count rule is not a threshold on its mean score, so its scalar effective bar
is absent. Known score graders remain attributed even when the root represents a
composite decision. Mixed trial graders remain Unknown. Unknown/custom model
metrics are never classified as deterministic merely because no judge was named.

The existing comparison reader still decides eligibility. Changed grading or
stimulus facts block comparison; unrecorded axes remain visible and strict mode
rejects them. No chance floor, sample uncertainty or statistical significance is
invented. This metadata alone does not implement native desktop Compare or its
pair-selection and revision checks.

With content capture off, stimulus hashes and captured content are omitted.
Content-free grading identity remains available. Callers of `AefEvalWriter` can
supply a complete `AefEvalRunOptions.Comparisons` map captured before execution;
omitting it preserves the historical unrecorded behavior. A partial map is refused.
Old sealed runs remain unchanged and cannot acquire comparison facts retroactively.
Generate fresh evidence rather than editing a seal or relaxing the reader.

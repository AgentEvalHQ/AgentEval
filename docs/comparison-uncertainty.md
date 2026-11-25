# Comparison uncertainty contract

This reusable backend contract is being wired into the bounded AEF comparison
query and native Studio. It does not freeze AEF or close G01 acceptance.

The unit is explicit: a recorded trial score, a recorded passed-state event, or
a matched case after repetitions have been collapsed. A final scalar with no
recorded repeat count does not become one stochastic sample. Missing, skipped,
inapplicable and error observations remain in the census. Scores are not silently
conditioned on whichever trials survived.

`IComparisonUncertaintyCalculator` reuses `IStatisticsCalculator` for means and
`ExactTests.ClopperPearson` for binomial rates. Bounded score means use a 95%
Hoeffding interval when finite metric bounds and at least two complete score
observations are recorded. A constant observed sample does not fabricate a
zero-width interval. The independence-within-arm assumption is visible; a run
does not prove its own sampling design.

Candidate-minus-baseline intervals use two 97.5% marginal intervals and their
conservative difference envelope. This is a 95% Bonferroni construction and does
not infer pairing or independence between arms. These are casewise bounds, with
no implied correction across the case family. A difference interval containing
zero means the effect was not resolved by that method; it does not prove equality.
Overlap of separate marginal intervals is not used as a significance test.

Recorded producer intervals retain their source, method, level and quantity
binding. An interval whose metric/aggregation cannot be established is displayed
as reported evidence, not silently attached to a different delta. A whole-pair
comparability refusal withholds every difference interval and inferential summary.

The bounded comparison query preserves selected roots and directly matching
case/path trial lines, counts missing observations, and limits total linked trial
work to 20,000 across both runs before statistical calculation. Its existing
2,000 selected-observation, 64 MiB capture and actual 2 MiB JSON ceilings remain.
Raw trial arrays stay in the verified backend snapshot; detached reports contain
censuses and estimates only. Cancellation and post-read selection revalidation
still apply.

New native eval rollups record `trialScoreAggregation` as
`arithmetic-mean-of-measured-trials` in the existing comparison extension before
sealing. Old sealed evidence is unchanged. Both missing aggregations are an
explicit unpinned axis; asymmetric/changed aggregation refuses the pair. Mean
intervals additionally require the complete recorded score population and agreement
with the selected root mean. Missing/error/non-decisive outcomes remain in the
census; they are not silently turned into zero scores or failed Bernoulli trials.
An interrupted planned population withholds calculated intervals. Producer intervals
retain source/method/level/metric binding separately, including benchmark-summary
units; judge `EvalScore.Confidence` is never converted to an interval.

Shared `PairedEvalComparer` sign tests remain separate from trial-mean uncertainty.
They use one selected rollup per matched case, oriented by metric direction and
grouped by complete metric meaning. Trial repetitions never inflate case n. Reports
include ties, excluded pairs, informative n, the minimum attainable p, and Bonferroni
adjusted p values across every metric group in the current report. No cross-run
pairing by trial ordinal is inferred. No informative pairs withhold the p value;
whole-pair refusal withholds every difference and case-family test.
The test census's `NotMeasuredPairs` counts unusable analysis inputs, including a
measured repeated scalar whose aggregation cannot be established. The per-case
trial census and selected AEF state preserve that distinction; it is not a claim
that every excluded source observation was missing.

All calculated bounds and tests are conditional on the stated sampling design:
independent observations, common Bernoulli probability for passed-state rates,
fixed outcome-independent sample sizes and equiprobable independent non-tied case
signs under the sign-test null. Evidence does not certify those assumptions. The
within-report adjustments do not correct exploratory selection across other runs
or repeated comparisons. Neither these calculations nor a reported p value supplies
a preregistration or automatic pass/fail authority.

The existing approximate Student-t helper is not substituted for these bounds:
its general-confidence behavior needs a separate review. No bootstrap seed,
model/provider call or private statistical engine is introduced.

Primary method references: [NIST exact binomial intervals](https://www.itl.nist.gov/div898/handbook/prc/section2/prc241.htm),
[Hoeffding's original bounded-variable paper](https://www.tandfonline.com/doi/abs/10.1080/01621459.1963.10500830),
and [the original paper on interval-overlap inference](https://www.tandfonline.com/doi/abs/10.1198/000313001317097960).

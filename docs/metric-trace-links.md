# Exact named-metric trace links

The incremental native writer keeps case execution and named-metric evidence
separate. Append metrics with explicit references when their producer observed
the supporting trace/span:

```csharp
session.AddWithTrace(result, caseId, caseExecution);
session.AddMetrics(caseId, [correctness],
    new Dictionary<string, AefTraceLink>
    {
        [correctness.MetricName] = observedJudgeSpan
    });
```

The two-argument overload remains available and never guesses a metric link from
its parent case, name or timestamps. In the new overload, every dictionary key
must name a metric in that append, and values must be non-null. Unknown/null
mappings are rejected before appending any metric. The case's own reference and
verdict are preserved; the metric retains its own grade or NotMeasured state.

These references are structural and remain with content capture off. If the run
contains local traces, ordinary AEF completion/verification requires every exact
reference to resolve inside the recorded data. Without local traces, an external
reference remains external and is not fetched or replaced. This extends the
producer API without changing AEF core or its corpus.

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Text.Json;
using AgentEval.Cli.Infrastructure;
using AgentEval.Core;
using AgentEval.Core.Benchmarks;
using AgentEval.Memory.External.Models;
using AgentEval.Memory.External.TypedMemEval;
using AgentEval.Output;

namespace AgentEval.Cli.Commands;

/// <summary>
/// Implements the <c>agenteval bench typedmemeval</c> subcommand.
/// Closes the CLI ↔ <see cref="BenchmarkFamilyRegistry"/> gap where <c>bench --list</c>
/// advertised <c>typedmemeval</c> but no command existed to invoke it.
/// </summary>
/// <remarks>
/// <para>
/// Shape B / runner-style (ADR-017 Convention 3), like <see cref="BenchLongMemEvalCommand"/>:
/// the native <see cref="ExternalBenchmarkResult"/> does not fit the
/// <c>EvaluateAsync(EvalInput) → EvalResult</c> shape, so the native result is written to
/// <c>report-native.json</c> beside the canonical run manifest.
/// </para>
/// <para>
/// Needs a real model, from whichever provider <c>AI_INFERENCE_PROVIDER</c> selects (or
/// auto-detects) via <see cref="AzureChatAgentFactory.TryBuildChatClientFromEnv"/>; the one client
/// both answers and judges. One answer call plus one judge call per question, with bounded judge
/// retries increasing the total. There is no stub fallback because the judge round-trip IS the
/// correctness signal.
/// </para>
/// <para>
/// The corpora are embedded in the package, so unlike LongMemEval there is no dataset path, no
/// download step, and deliberately no path knob — the corpus identifier and hash in the result
/// answer "which corpus produced this number".
/// </para>
/// <para>
/// <b>Citation rule.</b> Results are cited as "TypedMemEval-&lt;Vertical&gt; &lt;revision&gt; (AgentEval)", the revision being <see cref="TypedMemEvalVerticalDescriptor.CorpusRevision"/>, and are
/// never summed or averaged with LongMemEval numbers. The console prints the typed outcome vector
/// with its denominators; <see cref="ExternalBenchmarkResult.OverallAccuracy"/> appears only under
/// an explicit compatibility label, because a single percentage is the thing this family exists to
/// replace.
/// </para>
/// </remarks>
public static class BenchTypedMemEvalCommand
{
    /// <summary>Runs the bench typedmemeval command using auto-discovered workspace root.</summary>
    public static Task<int> RunAsync(string vertical, string? subject, string? root, CancellationToken ct = default)
        => RunAsync(vertical, subject, root, captureEvidenceContent: false, chatClientOverride: null, ct);

    /// <summary>Runs the command with an explicit evidence-detail opt-in.</summary>
    /// <param name="captureEvidenceContent">
    /// Opt in to <see cref="EvidenceCaptureMode.Full"/>, which permits the adapter to attach the
    /// retrieved TEXT and not merely identifiers. Default false, and it must stay that way: the
    /// content is whatever the agent retrieved, so it may carry anything the corpus carries. The
    /// safe-schema screen still rejects credential-shaped and control-byte content under Full.
    /// </param>
    public static Task<int> RunAsync(
        string vertical, string? subject, string? root, bool captureEvidenceContent,
        CancellationToken ct = default, DirectoryInfo? aef = null, bool noAef = false, string? subjectVersion = null)
        => RunAsync(vertical, subject, root, captureEvidenceContent, chatClientOverride: null, ct, aef, noAef, subjectVersion);

    /// <summary>
    /// Turns the caller's evidence-detail choice into runner options, or null to take the runner's
    /// defaults.
    /// </summary>
    /// <remarks>
    /// Extracted so the opt-in is testable without a deployment. This is the seam that was missing:
    /// the command previously passed <c>options: null</c> unconditionally, so no caller could reach
    /// <see cref="EvidenceCaptureMode.Full"/> however they invoked it, and an adapter that honoured
    /// the request had its content rejected by the safe schema. The consuming project hit the same
    /// shape independently in their own facade — the mapping was faithful in both codebases and
    /// neither caller ever set the field.
    /// </remarks>
    internal static TypedMemEvalOptions? BuildRunOptions(bool captureEvidenceContent,
        int? judgeMaxOutputTokens = null, JudgeInconclusiveLimit? maxInconclusive = null,
        IReadOnlyList<string>? questionIds = null, bool captureRoleModels = false, bool captureJudgeVerdict = false)
        => captureEvidenceContent || judgeMaxOutputTokens.HasValue || maxInconclusive.HasValue ||
            questionIds is not null || captureRoleModels || captureJudgeVerdict
            ? new TypedMemEvalOptions
            {
                EvidenceCaptureMode = captureEvidenceContent ? EvidenceCaptureMode.Full : EvidenceCaptureMode.References,
                JudgeMaxOutputTokens = judgeMaxOutputTokens ?? TypedMemEvalOptions.DefaultJudgeMaxOutputTokens,
                CaptureJudgeDispatches = judgeMaxOutputTokens.HasValue,
                CaptureRoleModels = captureRoleModels,
                CaptureJudgeVerdict = captureJudgeVerdict,
                MaxInconclusive = maxInconclusive,
                QuestionIds = questionIds
            }
            : null;

    /// <summary>Internal overload exposed for tests; allows chat-client injection.</summary>
    internal static async Task<int> RunAsync(
        string vertical,
        string? subject,
        string? root,
        bool captureEvidenceContent,
        Microsoft.Extensions.AI.IChatClient? chatClientOverride,
        CancellationToken ct = default,
        DirectoryInfo? aef = null,
        bool noAef = false,
        string? subjectVersion = null,
        Action<QuestionResult>? onQuestionCompleted = null, IOutputStore? storeOverride = null,
        int? judgeMaxOutputTokens = null, JudgeInconclusiveLimit? maxInconclusive = null,
        IReadOnlyList<string>? questionIds = null, bool captureRoleModels = false, bool captureJudgeVerdict = false)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            Console.Error.WriteLine("Error: --subject is required.");
            return ExitCodes.UsageError;
        }

        // ── Resolve the vertical ─────────────────────────────────────────────
        // Checked before the workspace so a mistyped vertical answers with the list of verticals
        // rather than with a complaint about the current directory.
        var descriptor = TypedMemEvalVerticals.All.FirstOrDefault(
            d => string.Equals(d.Slug, vertical?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (descriptor is null)
        {
            Console.Error.WriteLine($"Unknown TypedMemEval vertical '{vertical}'. Known: " +
                string.Join(", ", TypedMemEvalVerticals.All.Select(d => d.Slug)));
            return ExitCodes.UsageError;
        }

        // ── Workspace setup ──────────────────────────────────────────────────
        if (root is not null)
        {
            var canonical = WorkspaceRootValidator.CanonicaliseOrNull(root);
            if (canonical is null) return 1;
            root = canonical;
        }
        var workspaceRoot = root ?? WorkspaceRootDiscovery.Find(Directory.GetCurrentDirectory());
        if (workspaceRoot is null)
        {
            Console.Error.WriteLine("Could not find a solution root (.sln, .slnx, or .git). " +
                "Provide --root or run from within a solution directory.");
            return 1;
        }

        var agentEvalDir = Path.Combine(workspaceRoot, ".agenteval");
        if (!Directory.Exists(agentEvalDir))
        {
            // `init` is the dataset scaffolder; `init-workspace` is what creates .agenteval/.
            Console.Error.WriteLine(
                $".agenteval/ not found at {agentEvalDir}. Run `agenteval init-workspace` first.");
            return 1;
        }

        // ── Anchor module init so the family is discoverable. ────────────────
        _ = typeof(TypedMemEvalRunner).Assembly;

        if (BenchmarkFamilyRegistry.TryGet("typedmemeval") is null)
        {
            Console.Error.WriteLine("typedmemeval family is not registered. Ensure AgentEval.Memory is referenced.");
            return 1;
        }

        // ── Resolve chat client ──────────────────────────────────────────────
        string? agentEndpoint = null;
        Microsoft.Extensions.AI.IChatClient chatClient;
        string deployment;
        if (chatClientOverride is not null)
        {
            chatClient = chatClientOverride;
            deployment = "override";
        }
        else
        {
            var (resolved, resolvedDeployment, exitCode, envEndpoint) = AzureChatAgentFactory.TryBuildChatClientFromEnvWithEndpoint();
            if (resolved is null) return exitCode;
            chatClient = resolved;
            agentEndpoint = envEndpoint;
            deployment = resolvedDeployment!;
        }

        // ── Build the agent-under-test ───────────────────────────────────────
        var agent = chatClient.AsEvaluableAgent(
            name: subject,
            systemPrompt: "You are a helpful assistant. Answer questions based on our conversation history.",
            includeHistory: true);

        // ── Persist setup ────────────────────────────────────────────────────
        var store = storeOverride ?? CliRunOutput.CreateStore(agentEvalDir);
        await CliRunOutput.SweepAsync(store, ct);
        var subjectIdentity = new SubjectIdentity(SubjectKind.Agent, subject);
        await store.EnsureSolutionAsync();
        await store.EnsureSubjectAsync(subjectIdentity);

        Console.WriteLine($"Running {descriptor.DisplayName} {descriptor.Revision} for subject '{subject}' against {deployment}...");
        Console.WriteLine($"   Corpus:              {descriptor.CorpusId} ({descriptor.QuestionCount} embedded questions, no download)");
        if (questionIds is not null)
            Console.WriteLine($"   Exact selection:     {questionIds.Count} questions");
        Console.WriteLine($"   Grounding:           {descriptor.RequiredGrounding}");
        Console.WriteLine("   Scoring:             typed outcome vector — no single percentage");
        if (captureEvidenceContent)
        {
            // Loud on purpose. This is the difference between storing which sessions were
            // retrieved and storing what they SAID, and nobody should discover it from a JSON
            // field after the run.
            Console.WriteLine();
            Console.WriteLine("   ⚠ EVIDENCE DETAIL:   content — retrieved TEXT will be stored in the result,");
            Console.WriteLine("                        not just identifiers. Use only on corpora you control.");
        }
        Console.WriteLine();

        // ── Run ──────────────────────────────────────────────────────────────
        ExternalBenchmarkResult? result = null;
        byte[]? nativeReportJson = null;
        AgentEval.Results.Suites.SuiteDefinitionManifest? suiteDefinition = null;
        var completed = new List<QuestionResult>();
        var startedAt = DateTimeOffset.UtcNow;
        string? storeRunId = null;
        AgentEval.Results.Adapters.Native.AefStoreV1Link? StoreLink() => storeRunId is null || store?.WorkspaceRoot is null ? null : new() { RunId = storeRunId };
        bool WriteEvidence(string? reason = null)
        {
            if (noAef) return false;
            var verticalName = descriptor.Vertical.ToString().ToLowerInvariant();
            var judgeModel = chatClientOverride is null ? deployment : null;
            var observed = result?.QuestionResults ?? completed;
            var (tree, caseExt) = result?.TypedOutcomes is null
                ? BenchAef.TypedTree(observed, null, verticalName, judgeModel)
                : BenchAef.TypedTree(result, verticalName, judgeModel);
            return BenchAef.WriteResult(aef, agentEvalDir, "typedmemeval", verticalName, subject!, subjectVersion,
                chatClientOverride is null ? AgentEval.Results.Writing.AefTargetMode.Live : AgentEval.Results.Writing.AefTargetMode.Mocked,
                tree, startedAt, DateTimeOffset.UtcNow, caseExt: MemoryJudgeEvidence.AddCases(observed, caseExt), abortReason: reason,
                emptyResults: result is null && completed.Count == 0, storeV1: StoreLink(), endpoint: agentEndpoint, definition: suiteDefinition,
                summaryExt: MemoryJudgeEvidence.AddSummary(TypedMemoryDiagnostics.Create(observed,
                    verticalName, complete: reason is null && result?.TypedOutcomes is not null), result?.JudgeIntegrity,
                    result?.Provenance?.RoleModels),
                nativeReportJson: nativeReportJson);
        }
        try
        {
            result = await new TypedMemEvalRunner(chatClient)
                .RunWithProgressAsync(agent, descriptor.Vertical,
                    BuildRunOptions(captureEvidenceContent, judgeMaxOutputTokens, maxInconclusive, questionIds,
                        captureRoleModels, captureJudgeVerdict), question =>
                {
                    completed.Add(question);
                    onQuestionCompleted?.Invoke(question);
                }, onPrepared: noAef ? null : plan => suiteDefinition = AgentEval.Cli.Infrastructure.ExternalMemorySuiteDefinition.Create(
                    "typedmemeval", descriptor.Vertical.ToString().ToLowerInvariant(), plan, chatClientOverride is null ? deployment : null,
                    chatClientOverride is null ? AgentEval.Cli.Infrastructure.ProviderChatClientFactory.Settings.ProviderTag : "override"), ct: ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (BenchmarkQuestionSelectionException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ExitCodes.UsageError;
        }
        catch (ArgumentException ex) when (ex.ParamName == "agent")
        {
            // The runner refuses this before its first provider call, and a stack trace would bury
            // the one thing the operator has to change about the agent under test.
            Console.Error.WriteLine($"✖ {descriptor.DisplayName} cannot run against agent '{subject}'.");
            Console.Error.WriteLine($"  This vertical runs under {descriptor.RequiredGrounding} grounding: session dates are");
            Console.Error.WriteLine("  delivered as real timestamps and never printed in the conversation, so the agent under");
            Console.Error.WriteLine("  test must implement AgentEval.Core.ITimestampedHistoryInjectableAgent.");
            Console.Error.WriteLine("  There is no text fallback: the dates a fallback would use are the ones this vertical");
            Console.Error.WriteLine("  exists to take away. AgentEval.Core.ChatClientAgentAdapter implements it, if a");
            Console.Error.WriteLine("  reference implementation helps.");
            return ExitCodes.RuntimeError;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"TypedMemEval run failed: {ex.GetType().Name}: {ex.Message}");
            return WriteEvidence(ct.IsCancellationRequested ? "cancelled" : "execution-error") ? ExitCodes.RuntimeError : 1;
        }

        var typed = result.TypedOutcomes;
        if (typed is null)
        {
            Console.Error.WriteLine(
                "TypedMemEval run produced no typed outcome vector. Refusing to report the compatibility " +
                "accuracy field in its place — it is not a TypedMemEval score.");
            WriteEvidence("missing-typed-outcomes");
            return ExitCodes.RuntimeError;
        }

        // Inconclusive and Unrun are not measurements, so they are excluded here: a run whose judge
        // never returned a verdict has measured nothing, however many questions it walked through.
        var measured = typed.Outcomes.Correct + typed.Outcomes.Wrong + typed.Outcomes.Abstained +
                       typed.Outcomes.Missed + typed.Outcomes.Premature;

        // ── Persist via output store ─────────────────────────────────────────
        string runId;
        string runDir;
        try
        {
            nativeReportJson = JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions { WriteIndented = true });
            var manifest = await store.StartRunAsync(
                subjectIdentity,
                new RunContext(
                    EvalProject: "AgentEval.Memory.TypedMemEval",
                    EvalProjectPath: "src/AgentEval.Memory/External/TypedMemEval/",
                    Harness: "BenchTypedMemEvalCommand",
                    Seed: result.Options.RandomSeed,
                    ParentInvocationId: null,
                    Kind: "benchmark"));
            runId = manifest.Run.RunId;
            storeRunId = runId;

            // Shape B / Convention 3 (ADR-017): the native result is "N questions → a typed outcome
            // vector", which doesn't fit the per-scenario EvalResult shape. Skip per-scenario writes
            // and persist the native result as report-native.json beside the manifest.

            // The schema's verdict vocabulary is PASS/FAIL/WARN/PENDING and this family publishes no
            // pass threshold — a cut-off would rebuild the single percentage it exists to replace.
            // WARN is the schema's indeterminate value and the only one of the four that does not
            // assert a gate outcome the run never measured; the typed vector below is the result.
            const string summaryVerdict = "WARN";
            var metrics = new Dictionary<string, double>
            {
                // The typed counts are the result. OverallAccuracy is deliberately absent: a
                // percentage key here is exactly what a dashboard would chart as the headline.
                ["typed_n"] = typed.Outcomes.N,
                ["typed_correct"] = typed.Outcomes.Correct,
                ["typed_correct_free_upper_bound"] =
                    typed.Guessing?.MaximumCorrectFromGuessing ?? 0,
                ["typed_wrong"] = typed.Outcomes.Wrong,
                ["typed_abstained"] = typed.Outcomes.Abstained,
                ["typed_missed"] = typed.Outcomes.Missed,
                ["typed_premature"] = typed.Outcomes.Premature,
                ["typed_inconclusive"] = typed.Outcomes.Inconclusive,
                ["typed_unrun"] = typed.Outcomes.Unrun,
                ["coverage_observed"] = typed.Coverage.Observed,
                ["attribution_evidence_present"] = typed.Attribution.EvidencePresent,
                ["attribution_evidence_absent"] = typed.Attribution.EvidenceAbsent,
                ["attribution_unobserved"] = typed.Attribution.Unobserved,
                ["attribution_observed_share"] = typed.Attribution.ObservedShare,
                ["judge_failure_policy"] = (int)result.Options.JudgeFailurePolicy,
                ["max_judge_retries"] = result.Options.MaxJudgeRetries,
                ["judge_max_output_tokens"] = result.Options.JudgeMaxOutputTokens,
                ["evidence_capture_mode"] = (int)result.Options.EvidenceCaptureMode,
                ["evidence_content_captured"] = result.Options.PersistsEvidenceContent ? 1 : 0,
                ["evidence_top_k"] = result.Options.EvidenceTopK
            };
            if (typed.Coverage.Mean is { } coverageMean) metrics["coverage_mean"] = coverageMean;
            if (typed.Coverage.CalibratedFloorMean is { } floorMean) metrics["coverage_calibrated_floor_mean"] = floorMean;
            if (typed.StaleRecall is { } stale) metrics["forgetting_stale_recall"] = stale;
            if (typed.OverForgetting is { } over) metrics["forgetting_over_forgetting"] = over;
            if (typed.MisattributedForgetting is { } misattributed) metrics["forgetting_misattributed"] = misattributed;
            if (typed.PairConsistency is { } pairs)
            {
                metrics["pairs"] = pairs.Pairs;
                metrics["pairs_both_arms_correct"] = pairs.BothArmsCorrect;
                metrics["pairs_premature_before"] = pairs.PrematureBefore;
                metrics["pairs_missed_after"] = pairs.MissedAfter;
                metrics["pairs_both_arms_same_outcome"] = pairs.TimeBlindPattern;
            }

            var summary = new RunSummary(
                SchemaVersion: "1.0",
                RunId: runId,
                Verdict: summaryVerdict,
                Stats: new RunStats(
                    Total: typed.Outcomes.N,
                    Passed: typed.Outcomes.Correct,
                    // Abstention is not a wrong answer, so it never lands in Failed; the schema's
                    // three live buckets keep it beside the judge failures instead.
                    Failed: typed.Outcomes.Wrong + typed.Outcomes.Missed + typed.Outcomes.Premature,
                    Warnings: typed.Outcomes.Abstained + typed.Outcomes.Inconclusive,
                    Skipped: typed.Outcomes.Unrun),
                Metrics: metrics);
            await store.CompleteRunAsync(manifest, summary, ct);

            // Resolve via the store so the report path matches the manifest exactly; hand-building
            // from the RAW subject diverges when FileSystemLayout.Sanitize rewrites the name (BUG-17).
            runDir = CliRunOutput.ReportDirectory(store, agentEvalDir, subjectIdentity, runId, "typedmemeval");
            await File.WriteAllBytesAsync(
                Path.Combine(runDir, "report-native.json"),
                nativeReportJson);
            MemoryJudgeEvidence.Print(result.JudgeIntegrity, "normal");
            PrintTypedReport(descriptor, result, typed, runId, runDir);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to persist TypedMemEval run: {ex.Message}");
            return WriteEvidence(ct.IsCancellationRequested ? "cancelled" : "execution-error") ? ExitCodes.RuntimeError : 1;
        }

        if (WriteEvidence()) return ExitCodes.RuntimeError;

        // GateIndeterminate (11) is the documented bench code for "no verdict"; 6 belongs to
        // `gatekeeper inspect`, and reusing it would make a script keyed on exit codes read a
        // TypedMemEval run that measured nothing as a gatekeeper result.
        return measured > 0 && result.JudgeIntegrity?.LimitExceeded is not true
            ? ExitCodes.Success : ExitCodes.GateIndeterminate;
    }

    private static void PrintTypedReport(
        TypedMemEvalVerticalDescriptor descriptor,
        ExternalBenchmarkResult result,
        TypedMemEvalReport typed,
        string runId,
        string runDir)
    {
        Console.WriteLine($"   Completed in {result.Duration.TotalSeconds:F1}s ({result.TotalLlmCalls} LLM calls)");
        Console.WriteLine();
        Console.WriteLine($"   Outcomes (n={typed.Outcomes.N})");
        Console.WriteLine($"     correct        {typed.Outcomes.Correct}");
        if (typed.Guessing is { } guessing)
        {
            // Printed HERE, beside correct, not in a footnote: this is the line that stops
            // "correct 35 of 80" being read as 44% understanding when 27 of it is free.
            // Procedural declares a chance floor on all 80 of its questions.
            Console.WriteLine(
                $"       of which free   <= {guessing.MaximumCorrectFromGuessing:0.0}   "
              + $"({guessing.QuestionsWithDeclaredFloor} of {guessing.QuestionsTotal} closed-choice; "
              + "guessing every one scores this much)");
        }
        Console.WriteLine($"     wrong          {typed.Outcomes.Wrong}");
        Console.WriteLine($"     abstained      {typed.Outcomes.Abstained}");
        Console.WriteLine($"     missed         {typed.Outcomes.Missed}");
        Console.WriteLine($"     premature      {typed.Outcomes.Premature}");
        Console.WriteLine($"     inconclusive   {typed.Outcomes.Inconclusive}   (not a measurement)");
        Console.WriteLine($"     unrun          {typed.Outcomes.Unrun}   (not a measurement)");

        Console.WriteLine();
        Console.WriteLine("   By shape (diagnostic strata — each n is printed because most hold 5–20 questions)");
        var shapeWidth = typed.ByShape.Count > 0 ? typed.ByShape.Keys.Max(k => k.Length) : 0;
        foreach (var (shape, counts) in typed.ByShape)
            Console.WriteLine($"     {shape.PadRight(shapeWidth)}  {FormatCounts(counts)}");

        if (typed.ByDistance is { Count: > 0 } byDistance)
        {
            Console.WriteLine();
            Console.WriteLine("   Outcome × distance (averaging this curve would destroy what the vertical measures)");
            foreach (var (distance, counts) in byDistance)
                Console.WriteLine($"     {distance,3} sessions  {FormatCounts(counts)}");
        }

        if (typed.PairConsistency is { } pairs)
        {
            Console.WriteLine();
            Console.WriteLine($"   Pair consistency (pairs={pairs.Pairs})");
            Console.WriteLine($"     both arms correct        {pairs.BothArmsCorrect}");
            Console.WriteLine($"     premature before-arm     {pairs.PrematureBefore}");
            Console.WriteLine($"     missed after-arm         {pairs.MissedAfter}");
            Console.WriteLine($"     time-blind pattern   {pairs.TimeBlindPattern}");
            Console.WriteLine("       gold flips between the arms by construction, so the excess over both-arms-correct");
            Console.WriteLine("       is the signature of a system that never received the query time.");
        }

        if (typed.StaleRecall is { } stale)
        {
            Console.WriteLine();
            Console.WriteLine("   Forgetting sub-counts");
            Console.WriteLine($"     stale recall               {stale}   (asserted the superseded value as current)");
            Console.WriteLine($"     over-forgetting            {typed.OverForgetting}   (claimed a still-valid fact is no longer known)");
            Console.WriteLine($"     mis-attributed forgetting  {typed.MisattributedForgetting}   (claimed to have forgotten something never stated)");
        }

        Console.WriteLine();
        Console.WriteLine($"   Coverage (K_ref={typed.ReferenceBudgetSessions})");
        Console.WriteLine($"     observed                 {typed.Coverage.Observed} of {typed.Outcomes.N} questions");
        Console.WriteLine($"     mean realised            {FormatCoverage(typed.Coverage.Mean)}");
        Console.WriteLine($"     calibrated floor (BM25)  {FormatCoverage(typed.Coverage.CalibratedFloorMean)}   (below the floor is retrieving worse than word matching)");

        Console.WriteLine();
        Console.WriteLine("   Evidence attribution");
        Console.WriteLine($"     evidence present   {typed.Attribution.EvidencePresent}");
        Console.WriteLine($"     evidence absent    {typed.Attribution.EvidenceAbsent}");
        Console.WriteLine($"     unobserved         {typed.Attribution.Unobserved}");
        Console.WriteLine($"     observed share     {typed.Attribution.ObservedShare:P1}   (level {typed.Attribution.Level}; 0% is no telemetry, not nothing retrieved)");

        if (typed.UnrunReasons.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("   Unrun questions");
            foreach (var (questionId, reason) in typed.UnrunReasons)
                Console.WriteLine($"     {questionId}: {reason}");
        }

        Console.WriteLine();
        Console.WriteLine($"   Compatibility field, NOT a TypedMemEval score: OverallAccuracy = {FormatPercent(result.OverallAccuracy)}");
        Console.WriteLine();
        Console.WriteLine("   Gate:      none — the family publishes no pass threshold, so the run is recorded as");
        Console.WriteLine("              indeterminate (WARN) rather than PASS or FAIL.");
        Console.WriteLine($"   Corpus:    {typed.CorpusId} (sha256 {typed.CorpusSha256[..12]}…)");
        Console.WriteLine($"   Run ID:    {runId}");
        Console.WriteLine($"   Reports:   {runDir}");
        Console.WriteLine($"   Native:    {Path.Combine(runDir, "report-native.json")}");
        Console.WriteLine();
        Console.WriteLine($"Cite as \"{descriptor.DisplayName} {descriptor.Revision} (AgentEval)\" — not comparable with LongMemEval.");
    }

    private static string FormatCounts(TypedMemEvalOutcomeCounts counts)
        => $"n={counts.N,-3} correct {counts.Correct,-3} wrong {counts.Wrong,-3} abstained {counts.Abstained,-3} " +
           $"missed {counts.Missed,-3} premature {counts.Premature,-3} inconclusive {counts.Inconclusive,-3} unrun {counts.Unrun}";

    // Null coverage means "not observed" and must never render as zero.
    private static string FormatCoverage(double? value) => value is { } coverage ? $"{coverage:F3}" : "not observed";

    private static string FormatPercent(double? value) => value is { } score ? $"{score:F1}%" : "n/a";
}

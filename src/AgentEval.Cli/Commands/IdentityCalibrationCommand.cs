// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEval.Cli.Infrastructure;
using AgentEval.Memory.External.Identity;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Adapters.Reading;

namespace AgentEval.Cli.Commands;

internal static class IdentityCalibrationCommand
{
    internal static Command Create()
    {
        var command = new Command("calibrate", "Evaluate registered Identity holdout gates from sealed local AEF.");
        var corpus = new Option<FileInfo>("--holdout") { Required = true, Description = "Identity holdout JSON file." };
        var digest = new Option<string>("--holdout-sha256") { Required = true, Description = "Pinned digest in sha256:<hex> form." };
        var runs = new Option<DirectoryInfo[]>("--runs")
        {
            Required = true, Arity = ArgumentArity.OneOrMore, AllowMultipleArgumentsPerToken = true,
            Description = "Sealed Identity AEF run directories, one per reference arm."
        };
        var weight = new Option<int?>("--wrong-weight") { Description = "Add the descriptive utility with a wrong-answer weight of 5, 10, or 20." };
        command.Add(corpus);
        command.Add(digest);
        command.Add(runs);
        command.Add(weight);
        command.SetAction((parsed, ct) =>
        {
            var directories = parsed.GetValue(runs)!;
            var wrongWeight = parsed.GetValue(weight);
            if (directories.Length > 5 || wrongWeight is not (null or 5 or 10 or 20))
            {
                Console.Error.WriteLine("Supply up to five run directories and an optional wrong-answer weight of 5, 10, or 20.");
                return Task.FromResult(ExitCodes.UsageError);
            }
            try
            {
                var holdout = IdentityBenchmark.LoadHoldout(parsed.GetValue(corpus)!.FullName, parsed.GetValue(digest)!);
                var arms = directories.Select(dir => ReadArm(dir.FullName, holdout, ct)).ToArray();
                var report = IdentityCalibration.Evaluate(holdout, arms, wrongWeight);
                Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
                if (!report.CompatibleCohort || !report.LiveEvidence || report.Gates.Any(gate => gate.Passed is null))
                    return Task.FromResult(ExitCodes.GateIndeterminate);
                return Task.FromResult(report.MeetsMeasuredCalibrationGates ? ExitCodes.Success : ExitCodes.GateFailed);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or JsonException
                or UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException)
            {
                Console.Error.WriteLine("Calibration requires the pinned holdout and compatible sealed Identity AEF runs.");
                return Task.FromResult(ExitCodes.UsageError);
            }
        });
        return command;
    }

    internal static IdentityCalibrationArm ReadArm(string directory, IdentityBenchmark holdout, CancellationToken ct)
    {
        var run = new AefRunEvidenceReader().Read(directory, ct: ct);
        var header = run.Header;
        var config = header.GetProperty("config");
        var recordedArm = config.GetProperty("arm").GetString();
        var arm = Enum.GetValues<IdentityArm>().SingleOrDefault(candidate =>
            candidate != IdentityArm.Subject && IdentityBenchmark.ArmName(candidate) == recordedArm);
        if (arm == IdentityArm.Subject || run.Info.Integrity != "intact" || run.Info.Imported || run.Info.RunHash is null)
            throw new InvalidDataException("Expected sealed native reference-arm evidence.");

        var prepared = holdout.Prepare(arm);
        var definition = IdentityEvidence.Freeze(prepared);
        var suite = header.GetProperty("suite");
        var plan = prepared.Plan;
        if (suite.GetProperty("ref").GetString() != definition.SuiteRef ||
            suite.GetProperty("digest").GetString() != definition.Digest)
            throw new InvalidDataException("Expected the sealed full holdout definition for this arm.");
        var applied = JsonNode.Parse(config.GetRawText())!.AsObject();
        var order = applied["executionOrder"]?.AsArray().Select(id => id?.GetValue<string>()).ToArray();
        applied.Remove("executionOrder");
        applied.Remove("answerModel");
        applied.Remove("judgeModel");
        if (order is null || !order.SequenceEqual(plan.QuestionIds) || !JsonNode.DeepEquals(applied, plan.Configuration))
            throw new InvalidDataException("The observed settings do not agree with the sealed Identity plan.");

        var rows = run.Results.Where(line => line.GetProperty("path").GetString() == AefCompositeRunWriter.CasePath)
            .Select(line => ReadCase(line)).ToArray();
        var mode = header.GetProperty("execution").GetProperty("targetMode").GetString();
        var deploymentRef = header.TryGetProperty("deployment", out var deployment) &&
            deployment.TryGetProperty("ref", out var reference) ? reference.GetString() : null;
        return new(arm, plan.CorpusDigest, plan.SelectedInputsDigest, config.GetProperty("rubricHash").GetString(),
            config.GetProperty("answerModel").GetString(), config.GetProperty("judgeModel").GetString(),
            run.Info.Status == "completed", mode == "live", run.Info.RunHash, rows)
        {
            DeploymentRef = deploymentRef
        };
    }

    private static IdentityCalibrationCase ReadCase(JsonElement line)
    {
        var extension = line.GetProperty("ext").GetProperty("agenteval.identity");
        var outcomeName = extension.GetProperty("outcome").GetString();
        var contextName = extension.GetProperty("contextExposure").GetString();
        if (extension.GetProperty("version").GetString() != "1.0" ||
            !Enum.TryParse<IdentityOutcome>(outcomeName, out var outcome) || outcome.ToString() != outcomeName ||
            !Enum.TryParse<IdentityObservation>(contextName, out var context) || context.ToString() != contextName ||
            (line.GetProperty("state").GetString() == "scored") != (outcome != IdentityOutcome.Unmeasured))
            throw new InvalidDataException("Invalid calibrated Identity case diagnostics.");
        if (outcome != IdentityOutcome.Unmeasured &&
            line.GetProperty("scores").EnumerateArray().Single(score => score.GetProperty("metric").GetString() == "score")
                .GetProperty("value").GetDouble() != (outcome == IdentityOutcome.Correct ? 1d : 0d))
            throw new InvalidDataException("The Identity case score disagrees with its recorded answer outcome.");
        return new(line.GetProperty("caseId").GetString()!, outcome, context);
    }
}

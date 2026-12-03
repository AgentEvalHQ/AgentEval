// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.CommandLine;
using System.Text.Json;
using AgentEval.Cli.Infrastructure;
using AgentEval.Memory.External.Identity;
using AgentEval.Memory.External.Models;
using AgentEval.Output;
using AgentEval.Results.Adapters.Native;
using AgentEval.Results.Writing;
using Microsoft.Extensions.AI;

namespace AgentEval.Cli.Commands;

internal static class BenchIdentityCommand
{
    internal static Command Create()
    {
        var command = new Command("identity", "Run the experimental memory Identity pilot.");
        var arm = new Option<string?>("--arm") { Description = "full-history (default), no-memory, lexical, name-only, or oracle." };
        var list = new Option<bool>("--list-cases") { Description = "List case IDs, families and matched pairs without a provider." };
        var dry = new Option<bool>("--dry-run") { Description = "Print the frozen selection and logical call bounds without a provider." };
        var subject = new Option<string?>("--subject") { Description = "Subject name to record in AEF." };
        var version = new Option<string?>("--subject-version") { Description = "Exact subject version to record in AEF." };
        var root = new Option<string?>("--root") { Description = "Workspace for Identity JSON and default AEF output." };
        var aef = new Option<DirectoryInfo?>("--aef") { Description = "AEF folder (default: workspace .agenteval/aef)." };
        var noAef = new Option<bool>("--no-aef") { Description = "Write only the safe Identity JSON report." };
        var holdout = new Option<FileInfo?>("--holdout") { Description = "Path to a separately maintained Identity holdout JSON corpus." };
        var digest = new Option<string?>("--holdout-sha256") { Description = "Required pinned digest for --holdout, in sha256:<hex> form." };
        command.Add(arm);
        command.Add(list);
        command.Add(dry);
        command.Add(subject);
        command.Add(version);
        command.Add(root);
        command.Add(aef);
        command.Add(noAef);
        command.Add(holdout);
        command.Add(digest);
        command.Add(IdentityCalibrationCommand.Create());
        var questions = new MemoryQuestionArguments(command);
        command.SetAction(async (parsed, ct) =>
        {
            var isDry = parsed.GetValue(dry);
            var isList = parsed.GetValue(list);
            var aefDirectory = parsed.GetValue(aef);
            var skipAef = parsed.GetValue(noAef);
            var rootPath = parsed.GetValue(root);
            var selected = await questions.ReadAsync(parsed, ct);
            if (selected.Error)
                return ExitCodes.UsageError;
            if (isList && (isDry || selected.Ids is not null || parsed.GetValue(arm) is not null))
            {
                Console.Error.WriteLine("Use --list-cases on its own to display the corpus roster.");
                return ExitCodes.UsageError;
            }
            if (skipAef && aefDirectory is not null)
            {
                Console.Error.WriteLine("Choose either --aef or --no-aef.");
                return ExitCodes.UsageError;
            }
            var requestedArm = parsed.GetValue(arm) ?? "full-history";
            var policy = Enum.GetValues<IdentityArm>().SingleOrDefault(
                a => a != IdentityArm.Subject && IdentityBenchmark.ArmName(a) == requestedArm);
            if (policy == IdentityArm.Subject)
            {
                Console.Error.WriteLine("Choose full-history, no-memory, lexical, name-only, or oracle for --arm.");
                return ExitCodes.UsageError;
            }

            var corpusFile = parsed.GetValue(holdout);
            var expectedDigest = parsed.GetValue(digest);
            if ((corpusFile is null) != (expectedDigest is null))
            {
                Console.Error.WriteLine("Supply --holdout and --holdout-sha256 together.");
                return ExitCodes.UsageError;
            }
            IdentityBenchmark benchmark;
            try
            {
                benchmark = corpusFile is null ? new IdentityBenchmark()
                    : IdentityBenchmark.LoadHoldout(corpusFile.FullName, expectedDigest!);
            }
            catch (InvalidDataException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitCodes.UsageError;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Console.Error.WriteLine("Identity could not load the pinned holdout. Check the file, digest and corpus schema.");
                return ExitCodes.UsageError;
            }
            if (isList)
            {
                foreach (var item in benchmark.Cases)
                    Console.WriteLine($"{item.Id}\t{item.Family}\t{item.WorldId}\t{item.PairId ?? "-"}" +
                        (item.Shape is null ? "" : $"\t{item.Shape}"));
                return ExitCodes.Success;
            }

            IdentityPreparedRun prepared;
            try
            {
                prepared = benchmark.Prepare(policy, selected.Ids);
            }
            catch (BenchmarkQuestionSelectionException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitCodes.UsageError;
            }
            if (rootPath is not null)
            {
                rootPath = WorkspaceRootValidator.CanonicaliseOrNull(rootPath);
                if (rootPath is null)
                    return ExitCodes.UsageError;
            }
            if (isDry)
            {
                var count = prepared.Plan.QuestionIds.Count;
                var config = prepared.Plan.Configuration;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    plan = prepared.Plan,
                    maximumAnswerCalls = count * (int)config["maxAnswerDispatchesPerCase"]!,
                    maximumJudgeCalls = count * (int)config["maxJudgeDispatchesPerCase"]!
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
                return ExitCodes.Success;
            }
            var name = parsed.GetValue(subject) ?? "identity-reference";
            return await RunAsync(prepared, name, rootPath, aefDirectory, skipAef, parsed.GetValue(version), ct);
        });
        return command;
    }

    internal static async Task<int> RunAsync(IdentityPreparedRun prepared, string subject, string? root,
        DirectoryInfo? aef, bool noAef, string? subjectVersion, CancellationToken ct, IChatClient? clientOverride = null)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Any(char.IsControl) ||
            subjectVersion is not null && (string.IsNullOrWhiteSpace(subjectVersion) || subjectVersion.Any(char.IsControl)))
        {
            Console.Error.WriteLine("Use a nonempty subject and exact version containing no control characters.");
            return ExitCodes.UsageError;
        }
        var workspace = root ?? WorkspaceRootDiscovery.Find(Directory.GetCurrentDirectory()) ?? Directory.GetCurrentDirectory();
        var workspaceOutput = Path.Combine(workspace, ".agenteval");
        var reportsRoot = Path.Combine(workspaceOutput, "identity");
        var runsRoot = aef?.FullName ?? Path.Combine(workspaceOutput, "aef");
        if (File.Exists(workspaceOutput) || File.Exists(reportsRoot) || !noAef && File.Exists(runsRoot))
        {
            Console.Error.WriteLine("Choose an output location with directories available for Identity and AEF.");
            return ExitCodes.UsageError;
        }
        var definition = noAef ? null : IdentityEvidence.Freeze(prepared);
        var resolved = clientOverride is null ? ProviderChatClientFactory.TryCreateWithMetadata("Identity answer and judge",
            generousTimeout: true) : (null, null, null, null, null);
        using var ownedClient = resolved.Item1;
        var client = clientOverride ?? ownedClient;
        if (client is null)
        {
            Console.Error.WriteLine(resolved.Item3 ?? "Configure a chat provider to run Identity.");
            return ExitCodes.RuntimeError;
        }
        var result = await new IdentityBenchmark().RunAsync(prepared, client, client, ct);
        var json = result.ToJson();
        try
        {
            var reports = Directory.CreateDirectory(Path.Combine(reportsRoot, Guid.NewGuid().ToString("N"))).FullName;
            var jsonPath = Path.Combine(reports, "identity.json");
            await File.WriteAllTextAsync(jsonPath, json, CancellationToken.None);
            Console.WriteLine($"Identity JSON  {jsonPath}");
            if (definition is not null)
            {
                var armName = IdentityBenchmark.ArmName(prepared.Arm);
                var (directory, hash) = IdentityEvidence.Write(runsRoot, result, definition,
                    IdentityEvidence.Project(result, resolved.Item5), json, new AefCompositeRunOptions
                    {
                        SubjectRef = AefEvalWriter.Ref("agent", subject),
                        SubjectVersion = subjectVersion,
                        TargetMode = clientOverride is null ? AefTargetMode.Live : AefTargetMode.Mocked,
                        Endpoint = resolved.Item4,
                        Lane = "identity",
                        SuiteRef = "bench:identity/" + armName,
                        Cli = AefCliOptions.Provenance,
                        ContentCapture = AefCliOptions.ContentCapture,
                        Seal = AefCliOptions.Seal,
                        Signer = AefCliOptions.Signer
                    });
                AefCliOptions.ReportSaved(directory, hash, subjectVersion);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Identity could not finish exporting its evidence ({ex.GetType().Name}).");
            return ExitCodes.RuntimeError;
        }
        Console.WriteLine(IdentityEvidence.Describe(result.Summary));
        if (!result.Complete)
            return ExitCodes.TestFailure;
        return result.Summary.Measured == 0 ? ExitCodes.GateIndeterminate : ExitCodes.Success;
    }
}

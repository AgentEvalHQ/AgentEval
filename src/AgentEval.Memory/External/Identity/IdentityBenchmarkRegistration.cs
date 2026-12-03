// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Runtime.CompilerServices;
using AgentEval.Core.Benchmarks;

namespace AgentEval.Memory.External.Identity;

internal static class IdentityBenchmarkRegistration
{
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register() => BenchmarkFamilyRegistry.Register(new BenchmarkFamily(
        name: "identity",
        description: "Experimental identity attribution and reader-context exposure across six memory task families.",
        defaultCostTier: CostTier.Medium,
        presets: [new BenchmarkPreset("pilot", "30 embedded synthetic questions and five reference arms", CostTier.Medium)],
        runnerType: typeof(IdentityBenchmark),
        runnerFactory: preset => preset.Trim().Equals("pilot", StringComparison.OrdinalIgnoreCase)
            ? new IdentityBenchmark() : throw new ArgumentException("Use the Identity pilot preset.", nameof(preset)),
        evaluateAsync: null,
        docLinkUrl: "https://github.com/AgentEvalHQ/AgentEval/blob/main/docs/benchmarks/identity/getting-started.md",
        owningAssemblyName: typeof(IdentityBenchmark).Assembly.GetName().Name));
}

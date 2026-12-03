// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.Text.Json.Serialization;
using AgentEval.Comparison;
using AgentEval.Core;
using Microsoft.Extensions.AI;

namespace AgentEval.Memory.External.Models;

/// <summary>Declared and client-reported model identity for one benchmark role.</summary>
/// <param name="RequestedModelId">Model declared by the caller, when available.</param>
/// <param name="ClientModelId">Model advertised by the client or subject, when available.</param>
/// <param name="ClientProvider">Provider advertised by the client or subject, when available.</param>
public sealed record BenchmarkRoleModel(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestedModelId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClientModelId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClientProvider);

/// <summary>Opt-in model and provider metadata from an arm's distinct answer and judge roles.</summary>
/// <param name="Answer">Identity advertised by the subject or projected oracle reader.</param>
/// <param name="Judge">Identity advertised by the benchmark's judging client.</param>
public sealed record BenchmarkRoleModels(BenchmarkRoleModel Answer, BenchmarkRoleModel Judge)
{
    internal static BenchmarkRoleModels? Capture(
        ExternalBenchmarkOptions options, IEvaluableAgent agent, IChatClient judge, string? requestedAnswerModel = null)
    {
        if (!options.CaptureRoleModels)
            return null;

        var answer = agent as IModelIdentifiable;
        var judgeMetadata = Read(() => judge.GetService<ChatClientMetadata>());
        return new BenchmarkRoleModels(
            new BenchmarkRoleModel(SafeIdentity(requestedAnswerModel),
                SafeIdentity(Read(() => answer?.ModelId)), SafeIdentity(Read(() => answer?.ProviderName))),
            new BenchmarkRoleModel(null,
                SafeIdentity(judgeMetadata?.DefaultModelId), SafeIdentity(judgeMetadata?.ProviderName)));
    }

    private static T? Read<T>(Func<T?> getValue) where T : class
    {
        try
        {
            return getValue();
        }
        catch
        {
            // A metadata read is optional, even for a client that advertises this service.
            return null;
        }
    }

    private static string? SafeIdentity(string? raw)
        => raw?.Trim() is { Length: > 0 and <= 256 } value && !value.Any(char.IsControl) ? value : null;
}

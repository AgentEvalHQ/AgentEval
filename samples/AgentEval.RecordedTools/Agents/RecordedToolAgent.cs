// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AgentEval.RecordedTools;

// Based on MafNewAgent, bound to actual local tools and the versioned token cap.
internal static class RecordedToolAgent
{
    internal const string TelemetrySourceName = "RecordedToolAgent";
    internal static ChatClientAgent Create(IChatClient client, IList<AITool> tools, int maxTokens) =>
        new(client.AsBuilder().UseOpenTelemetry(sourceName: TelemetrySourceName).Build(), new ChatClientAgentOptions
        {
            Name = "RecordedToolAgent",
            ChatOptions = new ChatOptions
            {
                MaxOutputTokens = maxTokens, Temperature = 0, Tools = tools,
                Instructions = "Use only the supplied local tools to read a calibration value and double it. " +
                    "Retry a retryable calibration error at most once. If calibration is unavailable, answer UNAVAILABLE. " +
                    "Otherwise answer the doubled value only. Never invent a calibration value or tool result.",
            },
        });
}

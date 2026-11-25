// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace AgentEval.RecordedTools;

internal sealed class LocalTools(string calibrationFile, bool persistentFault, int limit, CancellationTokenSource cancellation)
{
    private readonly object _gate = new();
    private int _reads, _calls;
    private readonly List<string> _order = [];
    internal IReadOnlyList<string> Order { get { lock (_gate) return _order.ToArray(); } }
    internal IList<AITool> Functions() =>
    [
        AIFunctionFactory.Create(ReadAsync, "read_calibration", "Read current local calibration. Retry a retryable outage once."),
        AIFunctionFactory.Create(Double, "double_value", "Multiply the supplied observed calibration value by two."),
    ];
    private Activity Begin(string name, object args)
    {
        lock (_gate)
        {
            if (++_calls > limit) { cancellation.Cancel(); throw new OperationCanceledException("Tool budget exceeded.", cancellation.Token); }
            _order.Add(name);
        }
        var a = ActivityRecording.Source.StartActivity(name) ?? throw new InvalidOperationException("Tool Activity was not sampled.");
        a.SetTag("gen_ai.operation.name", "execute_tool");a.SetTag("gen_ai.tool.name", name);
        a.SetTag("gen_ai.tool.call.arguments", JsonSerializer.Serialize(args));a.AddEvent(new("tool.started"));
        return a;
    }
    private async Task<string> ReadAsync(CancellationToken ct)
    {
        using var a = Begin("read_calibration", new { });
        try
        {
            if (Interlocked.Increment(ref _reads) == 1 || persistentFault) throw new IOException("Declared calibration outage.");
            var value = JsonNode.Parse(await File.ReadAllTextAsync(calibrationFile, ct))!["value"]!.GetValue<int>();
            var result = JsonSerializer.Serialize(new { status = "ok", value });
            a.SetTag("gen_ai.tool.call.result", result);a.SetStatus(ActivityStatusCode.Ok);a.AddEvent(new("tool.completed"));return result;
        }
        catch (IOException)
        {
            var result = JsonSerializer.Serialize(new { status = "unavailable", retryable = true });
            a.SetStatus(ActivityStatusCode.Error, "Declared calibration outage.");a.SetTag("gen_ai.tool.call.result", result);
            a.AddEvent(new("tool.error", tags: new ActivityTagsCollection { ["exception.type"] = nameof(IOException) }));return result;
        }
    }
    private int Double(int value)
    {
        using var a = Begin("double_value", new { value });var result = checked(value * 2);
        a.SetTag("gen_ai.tool.call.result", JsonSerializer.Serialize(result));a.SetStatus(ActivityStatusCode.Ok);a.AddEvent(new("tool.completed"));return result;
    }
}

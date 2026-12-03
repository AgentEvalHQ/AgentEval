// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Text.Json;
using AgentEval.Core;
using AgentEval.Providers;
using Azure;
using Azure.AI.OpenAI;
using Microsoft.Extensions.AI;
using OpenAI;

namespace AgentEval.RecordedTools;

internal sealed class BoundedProvider : DelegatingChatClient
{
    private int _calls;
    private readonly int _maxCalls, _maxTokens;
    private readonly HttpClient _http;
    internal int ModelCalls => _calls;
    internal TransportCapture Transport { get; }
    private BoundedProvider(IChatClient inner, HttpClient http, TransportCapture transport, int maxCalls, int maxTokens) : base(inner.WithMinimalReasoning())
    { _http = http;Transport = transport;_maxCalls = maxCalls;_maxTokens = maxTokens; }
    internal static BoundedProvider Create(InferenceProviderSettings s, string rawPath, int calls, int requests, int tokens)
    {
        if (s.Endpoint is not { } endpoint || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0
            || (endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && endpoint.IsLoopback))) throw new ArgumentException("Provider endpoint must be credential-free HTTPS or HTTP loopback.");
        var transport = new TransportCapture(rawPath, requests);var http = new HttpClient(transport) { Timeout = TimeSpan.FromSeconds(45) };
        var pipeline = new HttpClientPipelineTransport(http);
        IChatClient client = s.UsesAzureProtocol
            ? new AzureOpenAIClient(endpoint, new AzureKeyCredential(s.ApiKey!), new AzureOpenAIClientOptions { RetryPolicy = new ClientRetryPolicy(0), Transport = pipeline }).GetChatClient(s.Model!).AsIChatClient()
            : new OpenAIClient(new ApiKeyCredential(s.ApiKey ?? "no-key-needed"), new OpenAIClientOptions { Endpoint = endpoint, RetryPolicy = new ClientRetryPolicy(0), Transport = pipeline }).GetChatClient(s.Model!).AsIChatClient();
        return new(client, http, transport, calls, tokens);
    }
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _calls) > _maxCalls) throw new InvalidOperationException("Model invocation budget exceeded.");
        if (options?.MaxOutputTokens is null || options.MaxOutputTokens > _maxTokens) throw new InvalidOperationException("Output token cap missing or exceeded.");
        return base.GetResponseAsync(messages, options, cancellationToken);
    }
    protected override void Dispose(bool disposing) { base.Dispose(disposing);if (disposing) _http.Dispose(); }
}

// Captures bodies only in explicit ignored output. Never headers, credentials or endpoint query strings.
internal sealed class TransportCapture(string rawPath, int limit) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
{
    private int _requests;
    internal int Requests => Math.Min(_requests, limit);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var attempt = Interlocked.Increment(ref _requests);
        if (attempt > limit) throw new InvalidOperationException("Actual HTTP budget exceeded before sending.");
        var started = DateTimeOffset.UtcNow;var clock = Stopwatch.StartNew();
        var input = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        try
        {
            var response = await base.SendAsync(request, ct);
            var output = response.Content is null ? null : await response.Content.ReadAsStringAsync(ct);
            await File.AppendAllTextAsync(rawPath, JsonSerializer.Serialize(new { attempt, started, elapsedMs = clock.Elapsed.TotalMilliseconds, status = (int)response.StatusCode, requestBody = input, responseBody = output }) + "\n", CancellationToken.None);
            return response;
        }
        catch (Exception ex)
        {
            await File.AppendAllTextAsync(rawPath, JsonSerializer.Serialize(new { attempt, started, elapsedMs = clock.Elapsed.TotalMilliseconds, errorType = ex.GetType().Name, requestBody = input }) + "\n", CancellationToken.None);throw;
        }
    }
}

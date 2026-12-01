using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OrderTrackerBot.Application.Conversation;

namespace OrderTrackerBot.Infrastructure.Ai;

/// <summary>
/// Sits in front of every AI HTTP client. Each attempt (retries and failures included) is timed and, when the answer reports token usage,
/// priced from <see cref="OpenAiOptions.Prices"/>, then added to the current message's <see cref="ConversationTrace"/>. Outside a message
/// (no current trace) it does nothing. It only reads the answer; what the client receives is unchanged.
/// </summary>
public sealed class AiUsageHandler : DelegatingHandler
{
    /// <summary>The model a client asked for. Set on the request because a multipart or speech request does not echo it in the answer.</summary>
    public static readonly HttpRequestOptionsKey<string> ModelKey = new("ai.model");

    private readonly OpenAiOptions _options;

    public AiUsageHandler(IOptions<OpenAiOptions> options) => _options = options.Value;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var trace = ConversationTrace.Current;
        if (trace is null) return await base.SendAsync(request, cancellationToken);

        request.Options.TryGetValue(ModelKey, out var model);
        var endpoint = Endpoint(request.RequestUri);
        var started = Stopwatch.GetTimestamp();
        HttpResponseMessage? response = null;
        (int Prompt, int Completion)? tokens = null;
        try
        {
            response = await base.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode) tokens = await ReadUsageAsync(response, cancellationToken);
            return response;
        }
        catch
        {
            response?.Dispose();   // cancelled while reading usage: the client never gets this answer
            throw;
        }
        finally
        {
            var ms = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            trace.RecordApiCall(new AiApiCall(
                endpoint, model, ms, response is null ? 0 : (int)response.StatusCode,
                tokens?.Prompt, tokens?.Completion, tokens is { } t ? EstimateUsd(_options.Prices, model, t.Prompt, t.Completion) : null));
        }
    }

    /// <summary>Tokens × the model's rate per million. Null when the model has no configured rate (unknown, not free).</summary>
    public static decimal? EstimateUsd(IReadOnlyDictionary<string, AiTokenRate> prices, string? model, int promptTokens, int completionTokens) =>
        model is not null && prices.TryGetValue(model, out var rate)
            ? (promptTokens * rate.InputPerMillion + completionTokens * rate.OutputPerMillion) / 1_000_000m
            : null;

    /// <summary>
    /// Reads "usage" from a JSON answer: prompt_tokens / completion_tokens (chat, embeddings) or input_tokens / output_tokens (transcription).
    /// Null when there is none: a speech (audio) answer, a duration-only usage, or a body that is not JSON.
    /// </summary>
    public static (int Prompt, int Completion)? ParseUsage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("usage", out var usage)
                || usage.ValueKind != JsonValueKind.Object) return null;
            var prompt = Int(usage, "prompt_tokens") ?? Int(usage, "input_tokens");
            if (prompt is null) return null;
            return (prompt.Value, Int(usage, "completion_tokens") ?? Int(usage, "output_tokens") ?? 0);
        }
        catch (JsonException) { return null; }
    }

    private static async Task<(int, int)?> ReadUsageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType is not { } type || !type.Contains("json", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            // Buffered, so the client still reads the whole body afterwards.
            await response.Content.LoadIntoBufferAsync();
            return ParseUsage(await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;   // metering must never fail a call: the client reads (and reports) the body itself
        }
    }

    private static int? Int(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    /// <summary>The path after "/v1/", e.g. "chat/completions".</summary>
    private static string Endpoint(Uri? uri)
    {
        var path = uri?.AbsolutePath.Trim('/') ?? "";
        var v1 = path.IndexOf("v1/", StringComparison.Ordinal);
        var endpoint = v1 >= 0 ? path[(v1 + 3)..] : path;
        return endpoint.Length > 60 ? endpoint[..60] : endpoint;
    }
}

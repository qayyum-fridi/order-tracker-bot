using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OrderTrackerBot.Application.Conversation;

namespace OrderTrackerBot.Infrastructure.Ai;

/// <summary>
/// Sits in front of every AI HTTP client. Each attempt (retries and failures included) is timed and, when the answer reports token usage,
/// priced from <see cref="OpenAiOptions.Prices"/>, then added to the current message's <see cref="ConversationTrace"/>. Outside a message
/// (no current trace) nothing is traced. It only reads the answer; what the client receives is unchanged.
/// Every call also counts toward the shop-wide caps (<see cref="AiSpendGuard"/>); at a cap the call is not sent and the client gets a 403.
/// </summary>
public sealed class AiUsageHandler : DelegatingHandler
{
    /// <summary>The model a client asked for. Set on the request because a multipart or speech request does not echo it in the answer.</summary>
    public static readonly HttpRequestOptionsKey<string> ModelKey = new("ai.model");

    private readonly OpenAiOptions _options;

    private readonly AiSpendGuard? _spend;

    public AiUsageHandler(IOptions<OpenAiOptions> options, AiSpendGuard? spend = null)
    {
        _options = options.Value;
        _spend = spend;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Refused before anything is sent, so it costs nothing; every client already treats a 4xx as "AI unavailable".
        if (_spend is not null && !await _spend.AllowAsync(cancellationToken))
            return new HttpResponseMessage(HttpStatusCode.Forbidden) { RequestMessage = request, ReasonPhrase = "Shop AI spend cap reached" };

        var trace = ConversationTrace.Current;
        if (trace is null && _spend is null) return await base.SendAsync(request, cancellationToken);

        request.Options.TryGetValue(ModelKey, out var model);
        var endpoint = Endpoint(request.RequestUri);
        var picture = ConversationTrace.CurrentAiKind;
        var started = Stopwatch.GetTimestamp();
        HttpResponseMessage? response = null;
        (int Prompt, int Completion, int Cached)? tokens = null;
        double? audioSeconds = null;
        try
        {
            response = await base.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode) (tokens, audioSeconds) = await ReadUsageAsync(response, cancellationToken);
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
            var usd = audioSeconds is { } seconds ? EstimateAudioUsd(_options.Prices, model, seconds)
                : tokens is { } t ? EstimateUsd(_options.Prices, model, t.Prompt, t.Completion, t.Cached) : null;
            trace?.RecordApiCall(new AiApiCall(
                endpoint, model, ms, response is null ? 0 : (int)response.StatusCode, tokens?.Prompt, tokens?.Completion, usd,
                picture is null ? null : trace?.MediaId, picture));
            // Only a POST that answered is paid for (the warm-up GET is not).
            if (_spend is not null && request.Method == HttpMethod.Post && response is { IsSuccessStatusCode: true })
                await _spend.RecordAsync(usd);
        }
    }

    /// <summary>Tokens × the model's rate per million. Null when the model has no configured rate (unknown, not free).</summary>
    public static decimal? EstimateUsd(IReadOnlyDictionary<string, AiTokenRate> prices, string? model, int promptTokens, int completionTokens, int cachedTokens = 0) =>
        model is not null && prices.TryGetValue(model, out var rate)
            ? ((promptTokens - cachedTokens) * rate.InputPerMillion + cachedTokens * (rate.CachedInputPerMillion ?? rate.InputPerMillion) + completionTokens * rate.OutputPerMillion) / 1_000_000m
            : null;

    /// <summary>Seconds of audio times the model's per-minute rate (gpt-transcribe, billed by duration). Null when the model has no such rate.</summary>
    public static decimal? EstimateAudioUsd(IReadOnlyDictionary<string, AiTokenRate> prices, string? model, double seconds) =>
        model is not null && prices.TryGetValue(model, out var rate) && rate.AudioUsdPerMinute > 0
            ? (decimal)seconds / 60m * rate.AudioUsdPerMinute
            : null;

    /// <summary>Seconds from a speech answer billed by duration: {"usage":{"type":"duration","seconds":9}}. Null otherwise.</summary>
    public static double? ParseAudioSeconds(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("usage", out var usage)
                || usage.ValueKind != JsonValueKind.Object || !usage.TryGetProperty("seconds", out var s)
                || s.ValueKind != JsonValueKind.Number) return null;
            return s.GetDouble();
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Reads "usage" from a JSON answer: prompt_tokens / completion_tokens (chat, embeddings) or input_tokens / output_tokens (transcription).
    /// Null when there is none: a speech (audio) answer, a duration-only usage, or a body that is not JSON.
    /// </summary>
    public static (int Prompt, int Completion, int Cached)? ParseUsage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("usage", out var usage)
                || usage.ValueKind != JsonValueKind.Object) return null;
            var prompt = Int(usage, "prompt_tokens") ?? Int(usage, "input_tokens");
            if (prompt is null) return null;
            var cached = usage.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object ? Int(details, "cached_tokens") ?? 0 : 0;
            return (prompt.Value, Int(usage, "completion_tokens") ?? Int(usage, "output_tokens") ?? 0, Math.Clamp(cached, 0, prompt.Value));
        }
        catch (JsonException) { return null; }
    }

    private static async Task<((int Prompt, int Completion, int Cached)?, double?)> ReadUsageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType is not { } type || !type.Contains("json", StringComparison.OrdinalIgnoreCase))
            return (null, null);
        try
        {
            // Buffered, so the client still reads the whole body afterwards.
            await response.Content.LoadIntoBufferAsync();
            var body = await response.Content.ReadAsStringAsync(ct);
            return (ParseUsage(body), ParseAudioSeconds(body));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return (null, null);   // metering must never fail a call: the client reads (and reports) the body itself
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

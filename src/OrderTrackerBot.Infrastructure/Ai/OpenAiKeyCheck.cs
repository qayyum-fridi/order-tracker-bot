using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;

namespace OrderTrackerBot.Infrastructure.Ai;

/// <summary>What OpenAI last said about the key. <see cref="Unverified"/>: it could not be asked (offline, timeout, 429, 5xx), which says nothing about the key.</summary>
public enum OpenAiKeyVerdict { Accepted, Rejected, Unverified }

/// <summary>
/// Asks OpenAI whether the key works with GET /models, which costs no tokens. The answer is kept, so health probes do not call OpenAI each time:
/// 10 minutes for a clear answer, 1 minute for none. Probes that arrive together share one call.
/// </summary>
public sealed class OpenAiKeyCheck
{
    internal static readonly TimeSpan KeepAnswer = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan KeepNoAnswer = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private readonly HttpClient _http;
    private readonly OpenAiOptions _options;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (OpenAiKeyVerdict Verdict, DateTimeOffset Until)? _last;

    public OpenAiKeyCheck(HttpClient http, IOptions<OpenAiOptions> options, TimeProvider clock)
    {
        _http = http;
        _options = options.Value;
        _clock = clock;
    }

    public async Task<OpenAiKeyVerdict> VerdictAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_last is { } last && _clock.GetUtcNow() < last.Until) return last.Verdict;
            var verdict = await AskAsync();
            _last = (verdict, _clock.GetUtcNow() + (verdict == OpenAiKeyVerdict.Unverified ? KeepNoAnswer : KeepAnswer));
            return verdict;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<OpenAiKeyVerdict> AskAsync()
    {
        using var stop = new CancellationTokenSource(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{_options.BaseUrl.TrimEnd('/')}/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey.Trim());
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
            // Only 401 means a dead key: 403 is also what a working key without the "list models" permission gets.
            return response.StatusCode == HttpStatusCode.Unauthorized ? OpenAiKeyVerdict.Rejected
                : response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Forbidden ? OpenAiKeyVerdict.Accepted
                : OpenAiKeyVerdict.Unverified;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or FormatException or InvalidOperationException)
        {
            return OpenAiKeyVerdict.Unverified;
        }
    }
}

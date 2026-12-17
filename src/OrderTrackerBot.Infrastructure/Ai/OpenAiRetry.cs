using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace OrderTrackerBot.Infrastructure.Ai;

/// <summary>
/// POSTs a JSON body to OpenAI and returns a successful response. A dropped connection, 429 or 5xx is tried once more after a short pause
/// (the seller is waiting, so only one retry); other 4xx and cancellations fail at once.
/// </summary>
internal static class OpenAiRetry
{
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromMilliseconds(400);

    public static async Task<HttpResponseMessage> PostAsync(HttpClient http, OpenAiOptions options, string path, JsonObject body, string? model,
        TimeSpan delay, ILogger logger, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{options.BaseUrl.TrimEnd('/')}/{path}")
                {
                    Content = JsonContent.Create(body)
                };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", options.ApiKey);
                if (model is not null) request.Options.Set(AiUsageHandler.ModelKey, model);
                HttpResponseMessage response;
                try { response = await http.SendAsync(request, cancellationToken); }
                // The HttpClient's own timeout surfaces as a TaskCanceledException although nobody cancelled. Callers that stand down only on a real
                // cancellation (and the worker, which turns any exception into OTB-1005) must see a timeout, not a cancellation. A stalled call is not retried.
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"OpenAI {path} did not answer within the client timeout.", ex);
                }
                if (response.IsSuccessStatusCode) return response;

                var status = response.StatusCode;
                var retryable = status == (HttpStatusCode)429 || (int)status >= 500;
                if (!retryable || attempt >= 2)
                {
                    try { response.EnsureSuccessStatusCode(); }
                    finally { response.Dispose(); }
                }
                response.Dispose();
                logger.LogWarning("OpenAI {Path} answered {Status} — retrying once.", path, (int)status);
            }
            catch (HttpRequestException ex) when (attempt < 2 && ex.StatusCode is null)
            {
                logger.LogWarning(ex, "OpenAI {Path} connection failed — retrying once.", path);
            }
            await Task.Delay(delay, cancellationToken);
        }
    }
}

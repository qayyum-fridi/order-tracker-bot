using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

public class OpenAiRetryTimeoutTests
{
    private sealed class Throwing : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            throw new TaskCanceledException("The operation was canceled."); // what HttpClient.Timeout raises
        }
    }

    private static readonly OpenAiOptions Options = new() { ApiKey = "k", BaseUrl = "https://example.invalid/v1" };

    [Fact]
    public async Task ClientTimeout_IsATimeoutException_NotACancellation_AndIsNotRetried()
    {
        var handler = new Throwing();
        using var http = new HttpClient(handler);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            OpenAiRetry.PostAsync(http, Options, "chat/completions", new JsonObject(), null, TimeSpan.Zero, NullLogger.Instance, default));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task RealCancellation_StillPropagatesAsCancellation()
    {
        using var http = new HttpClient(new Throwing());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OpenAiRetry.PostAsync(http, Options, "chat/completions", new JsonObject(), null, TimeSpan.Zero, NullLogger.Instance, cts.Token));
    }
}

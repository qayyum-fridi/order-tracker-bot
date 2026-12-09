using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using OrderTrackerBot.Infrastructure.Alerts;
using Xunit;

namespace OrderTrackerBot.Tests;

public class FounderAlertNotifierTests
{
    private sealed class Handler(HttpStatusCode status, bool throws = false) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (throws) throw new HttpRequestException("down");
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(status);
        }
    }

    private static Mock<ILogger<FounderAlertNotifier>> NewLogger()
    {
        var logger = new Mock<ILogger<FounderAlertNotifier>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        return logger;
    }

    private static FounderAlertNotifier Create(Handler handler, string? url, ILogger<FounderAlertNotifier> logger) =>
        new(new HttpClient(handler), Options.Create(new FounderAlertOptions { WebhookUrl = url }), logger);

    private static void VerifyWarning(Mock<ILogger<FounderAlertNotifier>> logger, string fragment) =>
        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains(fragment)), It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);

    [Fact]
    public async Task Notify_PostsSellerIdAndMessage_ToTheWebhook()
    {
        var handler = new Handler(HttpStatusCode.OK);

        await Create(handler, "http://alerts.test/hook", NewLogger().Object).NotifyAsync(7, "hello founder");

        using var json = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal(7, json.RootElement.GetProperty("seller_id").GetInt32());
        Assert.Equal("hello founder", json.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Notify_DoesNothingBeyondLogging_WhenNoWebhookIsSet()
    {
        var handler = new Handler(HttpStatusCode.OK);

        await Create(handler, null, NewLogger().Object).NotifyAsync(1, "x");

        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task Notify_LogsAWarning_WhenTheWebhookRejectsTheAlert()
    {
        var logger = NewLogger();

        await Create(new Handler(HttpStatusCode.NotFound), "http://alerts.test/hook", logger.Object).NotifyAsync(1, "x");

        VerifyWarning(logger, "HTTP 404");
    }

    [Fact]
    public async Task Notify_DoesNotThrow_WhenTheWebhookIsDown()
    {
        var logger = NewLogger();

        await Create(new Handler(HttpStatusCode.OK, throws: true), "http://alerts.test/hook", logger.Object).NotifyAsync(1, "x");

        VerifyWarning(logger, "Failed to post founder alert");
    }
}

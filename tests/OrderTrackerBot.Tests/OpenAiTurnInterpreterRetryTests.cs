using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

// The understanding call has no older reader behind it for an idle seller, so a short outage is tried once more.
public class OpenAiTurnInterpreterRetryTests
{
    private sealed class Sequence(params HttpStatusCode?[] steps) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var step = steps[Math.Min(Calls++, steps.Length - 1)];
            if (step is null) throw new HttpRequestException("connection reset");
            var body = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = "{\"action\": \"show_catalog\"}" } } } });
            return Task.FromResult(new HttpResponseMessage(step.Value) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    private static async Task<(TurnAction? Action, int Calls)> AskAsync(params HttpStatusCode?[] steps)
    {
        var handler = new Sequence(steps);
        var interpreter = new OpenAiTurnInterpreter(new HttpClient(handler), Options.Create(new OpenAiOptions { ApiKey = "k" }),
            NullLogger<OpenAiTurnInterpreter>.Instance) { RetryDelay = TimeSpan.Zero };
        return (await interpreter.UnderstandAsync(new TurnContext(), "mere products dikhao"), handler.Calls);
    }

    [Theory]
    [InlineData(null)] // dropped connection
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Short_outage_is_tried_once_more(HttpStatusCode? first)
    {
        var (action, calls) = await AskAsync(first, HttpStatusCode.OK);

        Assert.Equal(TurnAction.ShowCatalog, action?.Action);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    public async Task Lasting_failure_gives_no_answer(HttpStatusCode status, int expectedCalls)
    {
        var (action, calls) = await AskAsync(status);

        Assert.Null(action);
        Assert.Equal(expectedCalls, calls);
    }
}

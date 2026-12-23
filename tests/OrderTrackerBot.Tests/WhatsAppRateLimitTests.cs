using System.Net;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Infrastructure.WhatsApp;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>A message Meta refuses for sending too fast is sent again; any other refusal is not.</summary>
public class WhatsAppRateLimitTests
{
    private static readonly string Limited = """{"error":{"message":"(#131056) pair rate limit hit","code":131056}}""";

    private sealed class Meta(params string[] refusals) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();
        public HttpStatusCode Refusal { get; init; } = HttpStatusCode.BadRequest;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return Bodies.Count <= refusals.Length
                ? new HttpResponseMessage(Refusal) { Content = new StringContent(refusals[Bodies.Count - 1], Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"messages":[{"id":"wamid.1"}]}""") };
        }
    }

    private static WhatsAppSender Sender(HttpMessageHandler meta, Mock<IIssueReporter> issues, double seconds = 0)
    {
        WhatsAppSender.RateLimitDelays = new[] { TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(seconds) };
        return new WhatsAppSender(new HttpClient(meta), Options.Create(new WhatsAppOptions { AccessToken = "t", PhoneNumberId = "1", GraphApiBaseUrl = "https://graph.test" }),
            Mock.Of<IOptionsMonitor<WhatsAppTemplatesOptions>>(), NullLogger<WhatsAppSender>.Instance, issues.Object, Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Production"));
    }

    private static async Task<int> SendAsync(Meta meta)
    {
        var issues = new Mock<IIssueReporter>();
        await Sender(meta, issues).SendTextMessageAsync("923001234567", "Order saved");
        return issues.Invocations.Count;
    }

    [Theory]
    [InlineData(131056)]
    [InlineData(130429)]
    public async Task RateLimited_IsSentAgain_AndNotReported(int code)
    {
        var meta = new Meta(Limited.Replace("131056", code.ToString()), Limited);

        Assert.Equal(0, await SendAsync(meta));

        Assert.Equal(3, meta.Bodies.Count);
        Assert.Single(meta.Bodies.Distinct());
    }

    [Fact]
    public async Task PairRateLimit_SucceedsOnTheSecondAttempt()
    {
        var meta = new Meta(Limited);
        Assert.Equal(0, await SendAsync(meta));
        Assert.Equal(2, meta.Bodies.Count);
    }

    [Fact]
    public async Task Http429_WithoutAMetaCode_IsSentAgain()
    {
        var meta = new Meta("slow down") { Refusal = HttpStatusCode.TooManyRequests };
        Assert.Equal(0, await SendAsync(meta));
        Assert.Equal(2, meta.Bodies.Count);
    }

    [Fact]
    public async Task AMessageWaitingForItsRetry_IsNotOvertaken()
    {
        var meta = new Meta(Limited);
        var issues = new Mock<IIssueReporter>();

        // Two senders, as in production: the first message is held up when the second one is sent.
        var first = Sender(meta, issues, 0.2).SendTextMessageAsync("923007654321", "first");
        var second = Sender(meta, issues, 0.2).SendTextMessageAsync("923007654321", "second");
        await Task.WhenAll(first, second);

        Assert.Equal(new[] { "first", "first", "second" }, meta.Bodies.Select(b => b.Contains("first") ? "first" : "second"));
    }

    [Fact]
    public async Task StillLimited_GivesUpAfterThreeTries_AndIsReported()
    {
        var meta = new Meta(Limited, Limited, Limited, Limited);
        Assert.Equal(1, await SendAsync(meta));
        Assert.Equal(3, meta.Bodies.Count);
    }

    [Theory]
    [InlineData("""{"error":{"message":"Recipient not in allowed list","code":131030}}""")]
    [InlineData("<html>bad gateway</html>")]
    [InlineData("""{"error":"text"}""")]
    [InlineData("")]
    public async Task OtherRefusals_AreNotRepeated(string body)
    {
        var meta = new Meta(body);
        Assert.Equal(1, await SendAsync(meta));
        Assert.Single(meta.Bodies);
    }
}

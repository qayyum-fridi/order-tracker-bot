using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

public class PictureReadRetryTests
{
    // Answers the chat call in order: one canned reply per request, the last one repeated.
    private sealed class ScriptedChatApi(params string[] contents) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var content = contents[Math.Min(Bodies.Count - 1, contents.Length - 1)];
            var body = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    private const string Cut = "{\"products\":[{\"name\":\"Chicken Karahi\",\"price\":1200},{\"name\":\"Chicken Karahi\",\"pri";
    private const string Whole = "{\"products\":[{\"name\":\"Chai\",\"price\":80,\"category\":\"chai\"},{\"name\":\"Paratha\",\"price\":70}]}";

    private static OpenAiOrderAssistant Assistant(HttpMessageHandler handler) =>
        new(new HttpClient(handler),
            Options.Create(new OpenAiOptions { ApiKey = "k", Model = "gpt-4o-mini", ProductReadModel = "gpt-4o" }),
            NullLogger<OpenAiOrderAssistant>.Instance,
            new Mock<IIssueReporter>().Object);

    private static readonly AiImageInput Photo = new(new byte[] { 1, 2, 3 }, "image/jpeg", null);

    [Fact]
    public async Task Cut_off_menu_answer_is_read_again_on_the_default_model()
    {
        var api = new ScriptedChatApi(Cut, Whole);

        var reading = await Assistant(api).ReadPictureAsync("products", Photo);

        Assert.Equal(2, reading!.Products.Count);
        Assert.Equal(2, api.Bodies.Count);
        Assert.Contains("\"model\":\"gpt-4o\"", api.Bodies[0]);
        Assert.Contains("\"model\":\"gpt-4o-mini\"", api.Bodies[1]);
    }

    [Fact]
    public async Task Menu_read_is_capped_so_a_repeating_answer_ends()
    {
        var api = new ScriptedChatApi(Whole);

        await Assistant(api).ReadPictureAsync("products", Photo);

        Assert.Contains($"\"max_completion_tokens\":{OpenAiOrderAssistant.PictureProductMaxTokens}", api.Bodies[0]);
    }

    [Fact]
    public async Task Successful_menu_read_makes_one_call()
    {
        var api = new ScriptedChatApi(Whole);

        var reading = await Assistant(api).ReadPictureAsync("products", Photo);

        Assert.Equal(2, reading!.Products.Count);
        Assert.Single(api.Bodies);
    }
}

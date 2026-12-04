using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

// A voice note is an inbound message like any other, and an advance said with a new order stays with that order.
public class VoiceInboundAndAdvanceTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();

    public void Dispose() => _dbFactory.Dispose();

    private async Task<List<string>> VoiceAsync(string? transcript)
    {
        using (var db = _dbFactory.CreateContext())
        {
            var ctx = new SessionContextData { PendingNotices = new() { "kiraya likh diya" } };
            db.Sellers.Add(new Seller
            {
                WhatsAppPhoneNumber = Phone, BusinessName = "Ali Store", OnboardingComplete = true,
                Session = new ConversationSession { State = ConversationState.Idle, ContextJson = ctx.ToJson() }
            });
            await db.SaveChangesAsync();
        }

        var sent = new List<string>();
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => sent.Add(t)).Returns(Task.CompletedTask);
        var media = new Mock<IWhatsAppMediaClient>();
        media.Setup(m => m.DownloadAsync("voice-1", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(transcript);
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TurnAction { Action = TurnAction.ShowCatalog });

        using var run = _dbFactory.CreateContext();
        await new ConversationEngine(run, Mock.Of<IAiOrderAssistant>(), sender.Object, Mock.Of<IFounderAlertNotifier>(), media: media.Object,
                transcriber: transcriber.Object, features: new FeatureOptions { ModelFirst = "on", VoiceAck = false }, turn: turn.Object)
            .HandleAudioMessageAsync(Phone, "voice-1");
        return sent;
    }

    [Theory]
    [InlineData("zara apni cheezein dikha dein na", "[voice voice-1] zara apni cheezein dikha dein na")]
    [InlineData("mere products dikhao", "mere products dikhao")] // run as typed text: that step is the one inbound row
    [InlineData(null, "[voice voice-1]")] // not understood: the seller still wrote to us
    public async Task AVoiceNote_IsLoggedAsInbound_AndOpensTheWindow(string? transcript, string logged)
    {
        var sent = await VoiceAsync(transcript);

        using var db = _dbFactory.CreateContext();
        Assert.Equal(new[] { logged }, await db.MessageLogs.Where(m => m.Direction == "inbound").Select(m => m.RawText).ToListAsync());
        Assert.Contains(sent, t => t.Contains("kiraya likh diya"));
        Assert.Null(SessionContextData.FromJson((await db.Sessions.SingleAsync()).ContextJson).PendingNotices);
    }

    private sealed class Answer(string content) : HttpMessageHandler
    {
        public string? Request { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = await request.Content!.ReadAsStringAsync(cancellationToken);
            var body = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task TheUnderstandingCall_CarriesAnAdvanceSaidWithANewOrder()
    {
        var api = new Answer("{\"action\":\"create_order\",\"orders\":[{\"customer_name\":\"Sara\",\"advance_paid\":500,\"items\":[{\"product_name\":\"Shirt\",\"quantity\":1}]}]}");
        var interpreter = new OpenAiTurnInterpreter(new HttpClient(api), Options.Create(new OpenAiOptions { ApiKey = "k" }),
            NullLogger<OpenAiTurnInterpreter>.Instance);

        var action = await interpreter.UnderstandAsync(new TurnContext(), "Sara ko 1 shirt, advance 500");

        Assert.Equal(500m, Assert.Single(action!.Orders).AdvancePaid);
        Assert.Contains("advance_paid", api.Request);
    }

    [Theory]
    [InlineData("Sara ko 1 shirt, advance 2500", 25000, new long[] { 25000 })]
    [InlineData("Sara ko 1 shirt, advance 2500", 2500, new long[0])]
    [InlineData("سارہ کو ایک شرٹ، ایڈوانس پانچ سو", 500, new long[0])]
    public void AnAdvanceTheSellerNeverSaid_IsNotTrusted(string message, int advance, long[] unsaid)
    {
        var action = new TurnAction { Action = TurnAction.CreateOrder, Orders = { new AiOrderDraft { CustomerName = "Sara", AdvancePaid = advance } } };

        Assert.Equal(unsaid, ConversationEngine.UnquotedAmounts(action, message));
    }
}

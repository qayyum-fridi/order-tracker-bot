using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

// A product waits for Save / Cancel (the session state stays Idle). A spoken yes / no must answer that screen, not be read as a new sentence by the model.
public class ProductConfirmVoiceTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<ITurnInterpreter> _turn = new();

    public ProductConfirmVoiceTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        // The model would read a bare "haan" at an idle shop as chat: it has no yes / no action.
        _turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TurnAction { Action = TurnAction.HelpOrChat });
    }

    public void Dispose() => _dbFactory.Dispose();

    private ConversationEngine Engine(AppDbContext db, string? transcript)
    {
        var media = new Mock<IWhatsAppMediaClient>();
        media.Setup(m => m.DownloadAsync("voice-1", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(transcript);
        return new ConversationEngine(db, Mock.Of<IAiOrderAssistant>(), _sender.Object, Mock.Of<IFounderAlertNotifier>(), media: media.Object,
            transcriber: transcriber.Object, turn: _turn.Object,
            features: new FeatureOptions { ModelFirst = "on", VoiceAck = false, ProductConfirmation = true });
    }

    private async Task PreviewAsync()
    {
        using (var db = _dbFactory.CreateContext())
        {
            db.Sellers.Add(new Seller
            {
                WhatsAppPhoneNumber = Phone, BusinessName = "Ali Store", OnboardingComplete = true,
                Session = new ConversationSession { State = ConversationState.Idle, ContextJson = new SessionContextData().ToJson() }
            });
            await db.SaveChangesAsync();
        }
        using var run = _dbFactory.CreateContext();
        await Engine(run, null).HandleIncomingMessageAsync(Phone, "Lawn Suit - 3500", default);
        Assert.Contains(_sent, m => m.Contains("Lawn Suit"));
        _sent.Clear();
    }

    private async Task SpeakAsync(string transcript)
    {
        using var run = _dbFactory.CreateContext();
        await Engine(run, transcript).HandleAudioMessageAsync(Phone, "voice-1");
    }

    [Theory]
    [InlineData("haan")]
    [InlineData("Yes.")]
    [InlineData("haan kar do")]
    [InlineData("save kar do")]
    [InlineData("ہاں")]
    [InlineData("حصے سیو کر دو.")]                                                    // Whisper's "اسے سیو کر دو"
    [InlineData("اس کو سیو کر دو دھیان سے.")]
    [InlineData("یہ پروڈکٹ جو بھی ابھی میرے سامنے کھلا ہے اس کو سیو کرو۔")]
    public async Task ASpokenYes_SavesTheWaitingProduct(string transcript)
    {
        await PreviewAsync();

        await SpeakAsync(transcript);

        using var db = _dbFactory.CreateContext();
        Assert.Equal("Lawn Suit", (await db.Products.SingleAsync()).Name);
        _turn.Verify(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("theek hai")]
    [InlineData("ٹھیک ہے۔")]
    public async Task SpokenAgreement_SavesNothing_AndShowsTheCardAgain(string transcript)
    {
        await PreviewAsync();

        await SpeakAsync(transcript);

        using var db = _dbFactory.CreateContext();
        Assert.Equal(0, await db.Products.CountAsync());
        Assert.NotNull(SessionContextData.FromJson((await db.Sessions.SingleAsync()).ContextJson).PendingProductJson);
    }

    [Theory]
    [InlineData("nahi")]
    [InlineData("rehne do")]
    public async Task ASpokenNo_DropsTheWaitingProduct_AndSaysSo(string transcript)
    {
        await PreviewAsync();

        await SpeakAsync(transcript);

        using var db = _dbFactory.CreateContext();
        Assert.Equal(0, await db.Products.CountAsync());
        Assert.Contains(_sent, m => m.Contains(MessageTemplates.Get("commands.051")));
    }

    [Theory]
    [InlineData("price 3800", 3800)]
    [InlineData("Stock 20.", 3500)]
    public async Task ASpokenPriceOrStock_CorrectsTheWaitingProduct_WithoutTheModel(string transcript, int expectedPrice)
    {
        await PreviewAsync();

        await SpeakAsync(transcript);
        Assert.Equal(0, await _dbFactory.CreateContext().Products.CountAsync()); // shown again, not saved
        await SpeakAsync("haan");

        using var db = _dbFactory.CreateContext();
        Assert.Equal(expectedPrice, (int)(await db.Products.SingleAsync()).Price);
        _turn.Verify(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ASpokenSentenceThatIsNoAnswer_StillGoesToTheModel_AndDropsNothingSilently()
    {
        await PreviewAsync();

        await SpeakAsync("kuch aur batao bhai");

        _turn.Verify(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}

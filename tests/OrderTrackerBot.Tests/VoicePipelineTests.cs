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

// The voice turn after the transcript is in: no AI call for a plain yes / no, one call for a messy note, and a stage that runs out of time fails fast
// with its name and leaves the seller and the open draft as they were.
// Runs alone: these tests set the engine's static voice budgets, and the timeout test needs its timers to fire on time,
// which they do not (minutes late) while the parallel suite keeps the thread pool busy.
[CollectionDefinition(nameof(VoicePipelineTests), DisableParallelization = true)]
[Collection(nameof(VoicePipelineTests))]
public class VoicePipelineTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<ITurnInterpreter> _turn = new();
    private readonly List<string> _logs = new();

    private sealed class ListLog : Microsoft.Extensions.Logging.ILogger<ConversationEngine>
    {
        private readonly List<string> _into;
        public ListLog(List<string> into) => _into = into;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning) _into.Add(formatter(state, exception)); }
    }
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly TimeSpan _retryBudget = ConversationEngine.VoiceRetryStageBudget;
    private readonly TimeSpan _total = ConversationEngine.VoiceTotalBudget;
    private readonly TimeSpan _budget = ConversationEngine.VoiceStageBudget;

    public VoicePipelineTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        _turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TurnAction { Action = TurnAction.HelpOrChat });
    }

    public void Dispose()
    {
        ConversationEngine.VoiceRetryStageBudget = _retryBudget;
        ConversationEngine.VoiceStageBudget = _budget;
        ConversationEngine.VoiceTotalBudget = _total;
        _dbFactory.Dispose();
    }

    private ConversationEngine Engine(AppDbContext db, string transcript)
    {
        var media = new Mock<IWhatsAppMediaClient>();
        media.Setup(m => m.DownloadAsync("voice-1", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(transcript);
        return new ConversationEngine(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(), media: media.Object, transcriber: transcriber.Object,
            turn: _turn.Object, logger: new ListLog(_logs), features: new FeatureOptions { ModelFirst = "on", VoiceAck = false, ProductConfirmation = true, ShortcutButtons = false, SuggestionButtons = false });
    }

    private async Task SeedAsync(bool openProduct, bool withCatalog = false)
    {
        using var db = _dbFactory.CreateContext();
        var ctx = new SessionContextData();
        var seller = new Seller
        {
            WhatsAppPhoneNumber = Phone, BusinessName = "qayyum fridi Boutique", BusinessType = "Clothing", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle, ContextJson = ctx.ToJson() }
        };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        if (withCatalog) db.Products.Add(new Product { SellerId = seller.Id, Name = "lawn suit", Price = 2500 });
        await db.SaveChangesAsync();
        if (openProduct)
        {
            using var run = _dbFactory.CreateContext();
            await Engine(run, "unused").HandleIncomingMessageAsync(Phone, "Cotton Suit - 2400", default);
            _sent.Clear();
        }
    }

    private async Task SpeakAsync(string transcript)
    {
        using var run = _dbFactory.CreateContext();
        await Engine(run, transcript).HandleAudioMessageAsync(Phone, "voice-1");
    }

    [Theory]
    [InlineData("حصے سیو کر دو.")]
    [InlineData("اس کو سیو کر دو دھیان سے.")]
    public async Task WhisperSaveSentence_WithAnOpenProductCard_SavesWithZeroAiCalls(string transcript)
    {
        await SeedAsync(openProduct: true);

        await SpeakAsync(transcript);

        using var db = _dbFactory.CreateContext();
        Assert.Equal("Cotton Suit", (await db.Products.SingleAsync()).Name);
        _turn.Verify(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(_ai.Invocations);
    }

    [Fact]
    public async Task ASlowInterpreter_IsCutOffAtItsBudget_NamesNothingToTheSeller_AndLeavesTheSellerAsHeWas()
    {
        // No product card is open here: a card meets any other sentence by being dropped with a notice (existing behaviour), which is not what this test is about.
        await SeedAsync(openProduct: false, withCatalog: true);
        ConversationEngine.VoiceRetryStageBudget = TimeSpan.FromSeconds(2);
        ConversationEngine.VoiceTotalBudget = TimeSpan.FromSeconds(8);
        _turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .Returns<TurnContext, string, AiImageInput?, CancellationToken>(async (_, _, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; });
        var clock = System.Diagnostics.Stopwatch.StartNew();

        await SpeakAsync("is product ka rang badal do aur doosra product bhi dikhao");

        var understood = _turn.Invocations.Count(i => i.Method.Name == "UnderstandAsync");
        var aiCalls = string.Join(",", _ai.Invocations.Select(i => i.Method.Name));
        var sentHead = string.Join(" | ", _sent.Select(m => m.Length > 40 ? m[..40] : m));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"took {clock.Elapsed}; interpreter calls={understood}; ai={aiCalls}; sent={sentHead}; logs={string.Join(" || ", _logs)}");
        Assert.Contains(_sent, m => m == MessageTemplates.Get("voice-confirm.timeout"));
        Assert.DoesNotContain(_sent, m => m.Contains("OTB-") || m.Contains("\"start\""));
        using var db = _dbFactory.CreateContext();
        var seller = await db.Sellers.Include(s => s.Session).SingleAsync();
        Assert.True(seller.OnboardingComplete);
        Assert.Equal("qayyum fridi Boutique", seller.BusinessName);
        Assert.Equal(ConversationState.Idle, seller.Session!.State);
        Assert.Equal("lawn suit", (await db.Products.SingleAsync()).Name);                                // nothing was saved or changed
    }

    [Fact]
    public async Task AMessyOrderNote_IsReadByOneAiCall_AndOpensTheConfirmPreview()
    {
        await SeedAsync(openProduct: false, withCatalog: true);
        _turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TurnAction
            {
                Action = TurnAction.CreateOrder, Score = 10,
                Orders = new()
                {
                    new AiOrderDraft
                    {
                        CustomerName = "Sara", Phone = "03001234567", Address = "House 5 Gulberg Lahore",
                        Items = new() { new AiOrderItemDraft { ProductName = "lawn suit", Quantity = 2, MatchedCatalogProductName = "lawn suit", MatchConfidence = 1 } },
                    },
                },
            });

        await SpeakAsync("haan to sara ke liye wo do lawn suit likh lo na, number 03001234567, ghar gulberg lahore mein");

        Assert.Contains(_sent, m => m.StartsWith("📝 Confirm order:"));
        _turn.Verify(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()), Times.Once);
        _ai.Verify(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}

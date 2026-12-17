using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Tests.Confirmation;
using Xunit;

namespace OrderTrackerBot.Tests;

// An uncaptioned photo sent while idle gets three taps (Naya product / Order mein / Kharcha), never a dead end.
public class PhotoIdleButtonTests : IDisposable
{
    private const string Phone = "923001234599";

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();

    public PhotoIdleButtonTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _ai.Setup(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading());
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
    }

    public void Dispose() => _dbFactory.Dispose();

    private async Task<ConversationEngine> OnboardAsync(AppDbContext db)
    {
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha.collections", "Lawn Suit - 3500", "done" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        return engine;
    }

    [Fact]
    public async Task Uncaptioned_photo_while_idle_offers_three_buttons()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleImageMessageAsync(Phone, "media-1", null, default);

        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(),
            It.Is<IReadOnlyList<string>>(b => b.SequenceEqual(ConversationEngine.PhotoIdleButtons)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Photo_buttons_fit_whatsapp_title_limit()
    {
        foreach (var label in ConversationEngine.PhotoIdleButtons)
            Assert.True(label.Length <= 20, label);
    }

    [Theory]
    [InlineData("📦 Naya product", "products")]
    [InlineData("🧾 Order mein", "order")]
    [InlineData("💸 Kharcha", "expense")]
    [InlineData("📒 Hisaab", "ledger")]
    [InlineData("cancel", "other")]
    [InlineData("naya product", "products")]
    public void Photo_button_taps_parse_as_picture_types(string tap, string expected)
    {
        Assert.True(PictureLabels.TryParseReply(tap, out var kind));
        Assert.Equal(expected, kind);
    }

    [Fact]
    public void Idle_buttons_are_product_order_kharcha_and_the_text_says_cancel_still_works()
    {
        Assert.Equal(new[] { "📦 Naya product", "🧾 Order mein", "💸 Kharcha" }, ConversationEngine.PhotoIdleButtons);
        foreach (var label in ConversationEngine.LedgerPhotoButtons) Assert.True(label.Length <= 20, label);
        Assert.Contains("cancel", OrderTrackerBot.Application.Templates.MessageTemplates.Get("voice-confirm.029"));
        Assert.Contains("cancel", OrderTrackerBot.Application.Templates.MessageTemplates.Get("voice-confirm.060"));
    }

    [Fact]
    public async Task LedgerPage_IsAskedAboutAfterOneVisionCall_NoPriceListReread_NothingSaved()
    {
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", LooksLikeLedger = true });
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleImageMessageAsync(Phone, "media-ledger", null, default);

        _ai.Verify(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Once);
        _ai.Verify(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.Is<string>(b => b.Contains("roznamcha")),
            It.Is<IReadOnlyList<string>>(b => b.SequenceEqual(ConversationEngine.LedgerPhotoButtons)), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(db.Orders);
    }

    [Fact]
    public async Task LedgerPage_HisaabTap_ReadsTheSamePictureAsALedger()
    {
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", LooksLikeLedger = true });
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleImageMessageAsync(Phone, "media-ledger", null, default);

        await engine.HandleIncomingMessageAsync(Phone, "📒 Hisaab", default);

        _ai.Verify(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Once);
        _media.Verify(m => m.DownloadAsync("media-ledger", It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task OrderTap_OnARegisterPage_WarnsInsteadOfBuildingAnOrderFromManyLines()
    {
        var items = Enumerable.Range(1, 6).Select(i => new AiOrderItemDraft { ProductName = $"Line {i}", Quantity = 1 }).ToList();
        var sequence = new Queue<AiMessageAnalysis>(new[]
        {
            new AiMessageAnalysis { Intent = "unclear" },
            new AiMessageAnalysis { Intent = "new_order", IsOrderAttempt = true, Order = new AiOrderDraft { Items = items } },
        });
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => sequence.Count > 1 ? sequence.Dequeue() : sequence.Peek());
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleImageMessageAsync(Phone, "media-register", null, default);

        await engine.HandleIncomingMessageAsync(Phone, "🧾 Order mein", default);

        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.Is<string>(b => b.Contains("roznamcha")),
            It.Is<IReadOnlyList<string>>(b => b.SequenceEqual(ConversationEngine.LedgerPhotoButtons)), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(db.Orders);
    }

    [Fact]
    public void RegisterPage_Detection_NeedsTheFlagOrManyRowsWithNoCustomer()
    {
        AiOrderDraft Draft(int n, string? name, string? phone) => new() { CustomerName = name, Phone = phone, Items = Enumerable.Range(1, n).Select(i => new AiOrderItemDraft { ProductName = $"x{i}" }).ToList() };
        Assert.True(ConversationEngine.LooksLikeRegisterPage(new AiMessageAnalysis { LooksLikeLedger = true }));
        Assert.True(ConversationEngine.LooksLikeRegisterPage(new AiMessageAnalysis { Order = Draft(8, null, null) }));
        Assert.False(ConversationEngine.LooksLikeRegisterPage(new AiMessageAnalysis { Order = Draft(8, "Ayesha", null) }));
        Assert.False(ConversationEngine.LooksLikeRegisterPage(new AiMessageAnalysis { Order = Draft(2, null, null) }));
    }

    [Theory]
    [InlineData("catalog mein add karein", "products")]
    [InlineData("kharcha petrol 500", "expense")]
    public async Task CaptionedPhoto_SkipsTheQuestionAndReadsThatType(string caption, string expectedKind)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleImageMessageAsync(Phone, "media-cap", caption, default);

        _ai.Verify(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
        _ai.Verify(a => a.ReadPictureAsync(expectedKind, It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.Is<string>(b => b.Contains("Yeh tasveer kis kaam ki hai")),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OrderCaption_SkipsTheQuestion_AndReadsTheOrder()
    {
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order", IsOrderAttempt = true,
                Order = new AiOrderDraft { CustomerName = "Ayesha", Phone = "03001234567", Items = { new AiOrderItemDraft { ProductName = "Lawn Suit", Quantity = 1 } } }
            });
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleImageMessageAsync(Phone, "media-cap", "order", default);

        _ai.Verify(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Once);
        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.Is<string>(b => b.Contains("Yeh tasveer kis kaam ki hai")),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}

using Microsoft.EntityFrameworkCore;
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
    private readonly List<string> _sent = new();

    public PhotoIdleButtonTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _ai.Setup(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading());
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
    }

    public void Dispose() => _dbFactory.Dispose();

    private async Task<ConversationEngine> OnboardAsync(AppDbContext db)
    {
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, features: new FeatureOptions { LedgerOcr = true, ShortcutButtons = false, ConfirmButtons = false, SuggestionButtons = false });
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

    // Live: a picture left waiting for its type word earlier in the chat read "[📋 Catalog]" as "this picture is a product list".
    private static async Task LeavePictureWaitingAsync(AppDbContext db)
    {
        var session = db.Sessions.Single();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.PendingPictureMediaIds = new List<string> { "media-old" };
        ctx.PendingPictureAt = DateTime.UtcNow;
        session.ContextJson = ctx.ToJson();
        await db.SaveChangesAsync();
    }

    private static List<string>? WaitingPictures(AppDbContext db) =>
        SessionContextData.FromJson(db.Sessions.Single().ContextJson).PendingPictureMediaIds;

    [Theory]
    [InlineData("✅ Save")]
    [InlineData("❌ Cancel")]
    public async Task ProductCardAnswer_SavedOrCanceled_ForgetsTheWaitingPicture(string answer)
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object,
            features: new FeatureOptions { LedgerOcr = true, ProductConfirmation = true });
        await engine.HandleIncomingMessageAsync(Phone, "add product: Khaddar Shawl - 1800", default);
        Assert.NotNull(SessionContextData.FromJson(db.Sessions.Single().ContextJson).PendingProductJson);
        await LeavePictureWaitingAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, answer, default);

        Assert.Null(WaitingPictures(db));
    }

    [Theory]
    [InlineData("📋 Catalog")]
    [InlineData("orders today")]
    public async Task NavigationTapOrNewCommand_IsNeverReadAsTheWaitingPicturesType(string message)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await LeavePictureWaitingAsync(db);
        _sender.Invocations.Clear();

        await engine.HandleIncomingMessageAsync(Phone, message, default);

        _media.Verify(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _ai.Verify(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Null(WaitingPictures(db));
        if (message == "📋 Catalog")
            Assert.Contains(_sender.Invocations, i => i.Arguments.OfType<string>().Any(a => a.Contains("Aapka Product Catalog")));
    }

    [Theory]
    [InlineData("catalog", "Aapka Product Catalog")]
    [InlineData("Catalog", "Aapka Product Catalog")]
    [InlineData("menu", null)]
    [InlineData("orders", null)]
    [InlineData("cancel", null)]
    [InlineData("help", null)]
    public async Task ACommandTypedAtThePhotoTypeQuestion_LeavesItAndReadsNoPicture(string command, string? shown)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleImageMessageAsync(Phone, "media-1", null, default);
        Assert.NotNull(WaitingPictures(db));
        _ai.Invocations.Clear();
        _media.Invocations.Clear();
        _sender.Invocations.Clear();

        await engine.HandleIncomingMessageAsync(Phone, command, default);

        _media.Verify(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _ai.Verify(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Null(WaitingPictures(db));
        // The photo question is over: idle, or (for a word the AI must place) the general "what do you want" list, never the picture types.
        var session = db.Sessions.AsNoTracking().Single();
        var options = SessionContextData.FromJson(session.ContextJson).ClarificationOptions ?? new();
        Assert.True(session.State == OrderTrackerBot.Domain.Enums.ConversationState.Idle || options.Count > 0);
        Assert.DoesNotContain(options, o => o.Contains("Products ki list"));
        Assert.NotEmpty(_sender.Invocations);
        if (shown is not null) Assert.Contains(_sender.Invocations, i => i.Arguments.OfType<string>().Any(a => a.Contains(shown)));
    }

    [Theory]
    [InlineData("products")]
    [InlineData("yeh catalog hai")]
    [InlineData("Products ki list")]
    public async Task AnswerToThePhotoTypeQuestion_StillReadsThePictureAsProducts(string answer)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleImageMessageAsync(Phone, "media-1", null, default);
        _ai.Invocations.Clear();

        await engine.HandleIncomingMessageAsync(Phone, answer, default);

        _ai.Verify(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("order")]
    public async Task ANewerPictureThatWasAnswered_ForgetsTheOlderWaitingOne(string? caption)
    {
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order", IsOrderAttempt = true,
                Order = new AiOrderDraft { CustomerName = "Ayesha", Phone = "03001234567", Items = { new AiOrderItemDraft { ProductName = "Lawn Suit", Quantity = 1 } } }
            });
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await LeavePictureWaitingAsync(db);

        await engine.HandleImageMessageAsync(Phone, "media-new", caption, default);

        Assert.Null(WaitingPictures(db));
    }

    [Fact]
    public async Task CancelingAParkedPictureReading_ForgetsTheWaitingPicture()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await LeavePictureWaitingAsync(db);
        var session = db.Sessions.Single();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.PendingVoiceSteps = new List<string> { "expense 500 chai" };
        ctx.PendingVoiceFromPicture = true;
        ctx.PendingVoiceParkedAt = DateTime.UtcNow;
        session.ContextJson = ctx.ToJson();
        session.State = OrderTrackerBot.Domain.Enums.ConversationState.AwaitingVoiceConfirmation;
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, ConversationEngine.NoButtonLabel, default);

        Assert.Null(WaitingPictures(db));
    }

    [Fact]
    public async Task Yes_on_a_timed_out_picture_list_says_it_expired()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await LeavePictureWaitingAsync(db);
        var session = db.Sessions.Single();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.PendingVoiceSteps = new List<string> { "expense 500 chai" };
        ctx.PendingVoiceFromPicture = true;
        ctx.PendingVoiceParkedAt = DateTime.UtcNow.AddHours(-3);
        session.ContextJson = ctx.ToJson();
        session.State = OrderTrackerBot.Domain.Enums.ConversationState.AwaitingVoiceConfirmation;
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        Assert.Contains(_sent, m => m.Contains("Waqt guzarne ki wajah se yeh tasveer wali list expire"));
        Assert.DoesNotContain(_sent, m => m.Contains("order badal chuka"));
        Assert.Null(WaitingPictures(db));
        Assert.Equal(OrderTrackerBot.Domain.Enums.ConversationState.Idle, db.Sessions.Single().State);
        Assert.Null(SessionContextData.FromJson(db.Sessions.Single().ContextJson).PendingVoiceSteps);
    }

    [Fact]
    public async Task A_picture_list_inside_two_hours_is_still_saved_by_yes()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var session = db.Sessions.Single();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.PendingVoiceSteps = new List<string> { "expense 500 chai on 01/12/2026", "expense 700 petrol on 01/12/2026" };
        ctx.PendingVoiceFromPicture = true;
        ctx.PendingVoiceParkedAt = DateTime.UtcNow.AddMinutes(-100);
        session.ContextJson = ctx.ToJson();
        session.State = OrderTrackerBot.Domain.Enums.ConversationState.AwaitingVoiceConfirmation;
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        Assert.DoesNotContain(_sent, m => m.Contains("expire ho gayi") || m.Contains("naya kaam ho chuka"));
    }

    [Fact]
    public async Task Yes_on_a_picture_list_replaced_by_a_newer_action_says_so_without_calling_it_an_order()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var session = db.Sessions.Single();
        var sellerId = db.Sellers.Single().Id;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.PendingVoiceSteps = new List<string> { "expense 500 chai on 01/12/2026" };
        ctx.PendingVoiceFromPicture = true;
        ctx.PendingVoiceParkedAt = DateTime.UtcNow.AddMinutes(-5);
        ctx.PendingVoiceLogId = 0;
        session.ContextJson = ctx.ToJson();
        session.State = OrderTrackerBot.Domain.Enums.ConversationState.AwaitingVoiceConfirmation;
        db.ActionLogs.Add(new OrderTrackerBot.Domain.Entities.ActionLog { SellerId = sellerId, ActionType = OrderTrackerBot.Domain.Enums.ActionType.OrderCreated, PayloadJson = "{}" });
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        Assert.Contains(_sent, m => m.Contains("naya kaam shuru ho gaya") && m.Contains("tasveer"));
        Assert.DoesNotContain(_sent, m => m.Contains("order badal chuka"));
        Assert.Equal(OrderTrackerBot.Domain.Enums.ConversationState.Idle, db.Sessions.Single().State);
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

    // Live false positive: one COVANCE-H box on fabric, no caption, was answered as a roznamcha page. With ModelFirst on, the picture
    // passes through the turn call first; when that does not place it, Call #1 decides.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleProductBox_NotALedger_GetsTheProductPicker(bool modelFirst)
    {
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", LooksLikeLedger = false });
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        if (modelFirst)
        {
            var turn = new Mock<ITurnInterpreter>();
            turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TurnAction { Action = TurnAction.OutOfScope });
            engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object,
                features: new FeatureOptions { LedgerOcr = true, ModelFirst = "on" }, turn: turn.Object);
        }
        _sender.Invocations.Clear();

        await engine.HandleImageMessageAsync(Phone, "media-box", null, default);

        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(),
            It.Is<IReadOnlyList<string>>(b => b.Contains("📒 Roznamcha")), It.IsAny<CancellationToken>()), Times.Never);
        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(),
            It.Is<IReadOnlyList<string>>(b => b.SequenceEqual(new[] { "📦 Naya product", "🧾 Order mein", "💸 Kharcha" })), It.IsAny<CancellationToken>()), Times.Once);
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

        // The order tap was just tried and found a register, so it is not offered again.
        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.Is<string>(b => b.Contains("roznamcha")),
            It.Is<IReadOnlyList<string>>(b => b.SequenceEqual(new[] { "📒 Roznamcha", "💸 Kharcha" })), It.IsAny<CancellationToken>()), Times.Once);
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

    [Fact]
    public void RegisterPage_Detection_AnAddressOrAnyNamedCustomerOnThePageMeansOrders()
    {
        AiOrderDraft Draft(int n, string? name, string? address = null) => new() { CustomerName = name, Address = address, Items = Enumerable.Range(1, n).Select(i => new AiOrderItemDraft { ProductName = $"x{i}" }).ToList() };
        Assert.False(ConversationEngine.LooksLikeRegisterPage(new AiMessageAnalysis { Order = Draft(4, null, "House 5 Gulberg Lahore") }));
        Assert.False(ConversationEngine.LooksLikeRegisterPage(new AiMessageAnalysis { Order = Draft(4, null), AdditionalOrders = { Draft(1, "Sara") } }));
        Assert.True(ConversationEngine.LooksLikeRegisterPage(new AiMessageAnalysis { Order = Draft(1, null), AdditionalOrders = { Draft(5, null) } }));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Ayesha", false)]
    public async Task ModelFirst_CreateOrderFromAPicture_GoesToTheLedgerReaderOnlyWhenItLooksLikeARegister(string? customer, bool register)
    {
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", LooksLikeLedger = true });
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var order = new AiOrderDraft { CustomerName = customer, Items = Enumerable.Range(1, 8).Select(_ => new AiOrderItemDraft { ProductName = "Lawn Suit", Quantity = 1 }).ToList() };
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TurnAction { Action = TurnAction.CreateOrder, Score = 10, Orders = { order } });
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object,
            features: new FeatureOptions { LedgerOcr = true, ModelFirst = "on" }, turn: turn.Object);

        await engine.HandleImageMessageAsync(Phone, "media-mf", null, default);

        _ai.Verify(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), register ? Times.Once() : Times.Never());
        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.Is<string>(b => b.Contains("roznamcha")),
            It.Is<IReadOnlyList<string>>(b => b.SequenceEqual(ConversationEngine.LedgerPhotoButtons)), It.IsAny<CancellationToken>()), register ? Times.Once() : Times.Never());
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

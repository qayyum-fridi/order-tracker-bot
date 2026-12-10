using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Ai;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

// A voice answer to an open prompt is understood as a mid-flow action (skip_field, provide_field, reject_action, ...) and run by the step the bot
// is on. A missing optional phone never cancels the draft. The model itself is scripted here: what these tests cover is what the engine does with it.
public class MidFlowAnswerTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private TurnAction? _next;
    // The older readers used when the understanding call gives no mid-flow answer: null = they read nothing.
    private string? _route;
    private string? _yesNo;
    private AiVoiceInterpretation? _rewrite;
    private string _transcript = "";
    private int _notes;

    public void Dispose() => _dbFactory.Dispose();

    /// <summary>A shop with one product and an order draft for a new buyer, waiting for the buyer's phone.</summary>
    private async Task<(AppDbContext Db, Func<string, Task> Type, Func<string, TurnAction, Task> Speak)> AtPhoneStepAsync()
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        db.Products.Add(new Product { SellerId = seller.Id, Name = "Shirt", Price = 1800 });
        await db.SaveChangesAsync();

        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        var older = new Mock<IAiOrderAssistant>();
        older.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        older.Setup(a => a.ClassifyMidFlowReplyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _route);
        older.Setup(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string text, CancellationToken _) => _yesNo is null ? null : new AiYesNoReading { Answer = _yesNo, Quote = text });
        older.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _rewrite);
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _next);
        var media = new Mock<IWhatsAppMediaClient>();
        media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ((byte[] Bytes, string MimeType)?)(System.Text.Encoding.UTF8.GetBytes($"note-{++_notes}" + new string('.', 4096)), "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.Setup(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _transcript);
        var features = new FeatureOptions { ModelFirst = "on", MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false, DynamicAnswers = true };

        ConversationEngine Engine() => new(db, older.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), media: media.Object, features: features,
            transcriber: transcriber.Object, turn: turn.Object);

        _next = new TurnAction
        {
            Action = TurnAction.CreateOrder,
            Orders = { new AiOrderDraft { CustomerName = "Hina", Items = { new AiOrderItemDraft { ProductName = "Shirt", Quantity = 1 } } } },
        };
        await Engine().HandleIncomingMessageAsync(Phone, "Hina ko 1 shirt bhejni hai", default);
        Assert.Equal("Phone", (await ContextAsync(db)).PendingMissingField);
        _sent.Clear();

        return (db,
            async text => await Engine().HandleIncomingMessageAsync(Phone, text, default),
            async (transcript, understood) =>
            {
                _transcript = transcript;
                _next = understood;
                await Engine().HandleAudioMessageAsync(Phone, $"media-{_notes}", $"wamid-{_notes}-{transcript.Length}");
            });
    }

    private static async Task<ConversationSession> SessionAsync(AppDbContext db) => await db.Sessions.AsNoTracking().SingleAsync();

    private static async Task<SessionContextData> ContextAsync(AppDbContext db) => SessionContextData.FromJson((await SessionAsync(db)).ContextJson);

    [Theory]
    [InlineData("اس کو سکپ کر دے")]
    [InlineData("نمبر نہیں ہے")]
    [InlineData("baad mein bata dunga")]
    public async Task ASkippedPhone_KeepsTheDraft(string transcript)
    {
        var (db, _, speak) = await AtPhoneStepAsync();
        using var __ = db;

        await speak(transcript, new TurnAction { Action = TurnAction.SkipField });

        var ctx = await ContextAsync(db);
        Assert.NotNull(ctx.PendingOrder);
        Assert.True(ctx.PendingOrder!.PhoneLater);
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await SessionAsync(db)).State);
    }

    // Typed text mid-flow goes to the same understanding call: the engine acts on the meaning, whatever the words are.
    [Theory]
    [InlineData("woh bacha ghar bhool aaya parchi")]
    [InlineData("agli dafa pakka bhej dun ga ji")]
    public async Task ATypedDeferral_NoRuleKnows_SkipsTheOptionalPhone(string text)
    {
        var (db, type, _) = await AtPhoneStepAsync();
        using var __ = db;

        _next = new TurnAction { Action = TurnAction.SkipField };
        await type(text);

        Assert.True((await ContextAsync(db)).PendingOrder!.PhoneLater);
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await SessionAsync(db)).State);
    }

    [Fact]
    public async Task ATypedRejection_OfTheDraft_AsksBeforeDeleting()
    {
        var (db, type, _) = await AtPhoneStepAsync();
        using var __ = db;

        _next = new TurnAction { Action = TurnAction.RejectAction };
        await type("mera dil badal gaya is wale se");

        Assert.NotNull((await ContextAsync(db)).PendingOrder);
        Assert.Contains(_sent, m => m.Contains(MessageTemplates.Get("midflow.cancelask")));
    }

    [Theory]
    [InlineData(9, false)] // a model-read yes never saves by itself any more: it asks for an explicit YES
    [InlineData(5, false)]
    public async Task AReadYes_NeverSavesTheDraftOnItsOwn(int score, bool saved)
    {
        var (db, _, speak) = await AtPhoneStepAsync();
        using var __ = db;
        await speak("number nahi hai", new TurnAction { Action = TurnAction.SkipField });

        await speak("aho ji pakka karo", new TurnAction { Action = TurnAction.ConfirmAction, Score = score });

        Assert.Equal(saved ? 1 : 0, await db.Orders.CountAsync());
        if (!saved) Assert.NotNull((await ContextAsync(db)).PendingOrder);
    }

    [Fact]
    public async Task ASaidPhone_FillsTheDraft()
    {
        var (db, _, speak) = await AtPhoneStepAsync();
        using var __ = db;

        await speak("number hai 03001234567", new TurnAction { Action = TurnAction.ProvideField, Value = "03001234567" });

        Assert.Equal("03001234567", (await ContextAsync(db)).PendingOrder!.Phone);
    }

    // A "skip" read from a message with a number in it: the phone is kept, anything else is asked again; the draft is never lost.
    [Theory]
    [InlineData("o jee 0300 1234567 likh lao", "03001234567")]
    [InlineData("skip phone and change quantity to 2", null)]
    public async Task ASkipWithANumberInIt_IsNotRunAsASkip(string said, string? phone)
    {
        var (db, _, speak) = await AtPhoneStepAsync();
        using var __ = db;

        await speak(said, new TurnAction { Action = TurnAction.SkipField });

        var draft = (await ContextAsync(db)).PendingOrder!;
        Assert.Equal(phone, draft.Phone);
        Assert.False(draft.PhoneLater);
    }

    // Words with a number at the phone step look like a new order; when none starts, the open draft must still be there.
    [Fact]
    public async Task ATypedChangeWithANumber_AtThePhoneStep_KeepsTheDraft()
    {
        var (db, type, _) = await AtPhoneStepAsync();
        using var __ = db;
        _next = null;

        await type("change quantity to 2");

        var ctx = await ContextAsync(db);
        Assert.Equal("Hina", ctx.PendingOrder?.CustomerName);
        Assert.Equal(ConversationState.AwaitingOrderMissingFields, (await SessionAsync(db)).State);
    }

    [Fact]
    public async Task ARejectionByVoice_AsksFirst_ThenTheTypedCancelDropsTheDraft()
    {
        var (db, type, speak) = await AtPhoneStepAsync();
        using var __ = db;

        await speak("yeh order khatam kar do", new TurnAction { Action = TurnAction.RejectAction });

        Assert.NotNull((await ContextAsync(db)).PendingOrder);
        Assert.Contains(_sent, m => m.Contains(MessageTemplates.Get("midflow.cancelask")));

        await type(ConversationEngine.KeepDraftTap);
        Assert.NotNull((await ContextAsync(db)).PendingOrder);

        await type(ConversationEngine.CancelDraftTap);
        Assert.Null((await ContextAsync(db)).PendingOrder);
    }

    [Fact]
    public async Task ASkipAtTheNameStep_IsAsked_NeverSavedAsTheName()
    {
        var (db, _, speak) = await AtPhoneStepAsync();
        using var __ = db;
        var session = await db.Sessions.SingleAsync();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.PendingMissingField = "CustomerName";
        ctx.PendingOrder!.CustomerName = null;
        session.ContextJson = ctx.ToJson();
        await db.SaveChangesAsync();

        await speak("chhor do isko", new TurnAction { Action = TurnAction.SkipField });

        Assert.Null((await ContextAsync(db)).PendingOrder!.CustomerName);
        Assert.Equal(ConversationState.AwaitingOrderMissingFields, (await SessionAsync(db)).State);
        Assert.Contains(_sent, m => m.Contains(MessageTemplates.Get("midflow.required", "").Trim()));
    }

    private bool Asked => _sent.Any(m => m.Contains(MessageTemplates.Get("midflow.cancelask")));

    // Gap 1: the understanding call gives nothing, and an older reader guesses "cancel" / "no". Nothing is dropped until the tap.
    [Theory]
    [InlineData("cancel", null)]
    [InlineData(null, "no")]
    public async Task AFallbackCancelOfTheDraft_AsksFirst(string? route, string? yesNo)
    {
        var (db, type, speak) = await AtPhoneStepAsync();
        using var __ = db;
        await speak("number nahi hai", new TurnAction { Action = TurnAction.SkipField });
        _sent.Clear();
        _next = null;
        (_route, _yesNo) = (route, yesNo);

        await type("woh cheez ab nahi chahiye");

        Assert.True(Asked);
        Assert.NotNull((await ContextAsync(db)).PendingOrder);
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await SessionAsync(db)).State);

        (_route, _yesNo) = (null, null);
        await type(ConversationEngine.CancelDraftTap);
        Assert.Null((await ContextAsync(db)).PendingOrder);
    }

    [Fact]
    public async Task ARewrittenVoiceNo_AsksFirst_AndKeepsTheStep()
    {
        var (db, _, speak) = await AtPhoneStepAsync();
        using var __ = db;
        _rewrite = new AiVoiceInterpretation { Steps = { "cancel" }, Actions = { "command" } };

        await speak("acha woh jo bola tha usko dekh lena zara", new TurnAction { Action = TurnAction.HelpOrChat });

        Assert.True(Asked);
        Assert.NotNull((await ContextAsync(db)).PendingOrder);
        Assert.Equal(ConversationState.AwaitingOrderMissingFields, (await SessionAsync(db)).State);
    }

    // Gap 2: a product waiting for Save, or for its price, is unsaved work too.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARejectedPendingProduct_AsksFirst(bool waitingForSave)
    {
        var (db, type, _) = await AtPhoneStepAsync();
        using var __ = db;
        var session = await db.Sessions.SingleAsync();
        var ctx = new SessionContextData();
        if (waitingForSave) ctx.PendingProductJson = JsonSerializer.Serialize(new List<ProductLine> { new("Chadar", 1000, "piece", 1) });
        else
        {
            ctx.PendingPriceProducts = new() { "Chadar" };
            ctx.PendingPriceSetAt = DateTime.UtcNow;
        }
        session.State = ConversationState.Idle;
        session.ContextJson = ctx.ToJson();
        await db.SaveChangesAsync();
        _sent.Clear();

        _next = new TurnAction { Action = TurnAction.RejectAction };
        await type("is wali cheez se dil bhar gaya hai");

        Assert.True(Asked);
        var kept = await ContextAsync(db);
        Assert.True(waitingForSave ? kept.PendingProductJson is not null : kept.PendingPriceProducts is { Count: 1 });

        _next = null;
        await type(ConversationEngine.KeepDraftTap);
        kept = await ContextAsync(db);
        Assert.True(waitingForSave ? kept.PendingProductJson is not null : kept.PendingPriceProducts is { Count: 1 });

        await type(ConversationEngine.CancelDraftTap);
        kept = await ContextAsync(db);
        Assert.True(kept.PendingProductJson is null && kept.PendingPriceProducts is null);
        Assert.Equal(1, await db.Products.CountAsync());
    }

    [Fact]
    public void TheParser_KeepsTheValueOfAProvidedField()
    {
        using var json = JsonDocument.Parse("""{"action":"provide_field","value":"03001234567","score":9}""");

        var parsed = OpenAiTurnInterpreter.ParseOne(json.RootElement);

        Assert.Equal(TurnAction.ProvideField, parsed!.Action);
        Assert.Equal("03001234567", parsed.Value);
    }

    // ----- An answer and a new request in one message -----

    private static TurnAction SaraOrder() => new()
    {
        Action = TurnAction.CreateOrder,
        Orders = { new AiOrderDraft { CustomerName = "Sara", Items = { new AiOrderItemDraft { ProductName = "Shirt", Quantity = 2 } } } },
    };

    [Fact]
    public async Task APhoneAndANewOrderInOneNote_TakesThePhone_ThenRunsTheNewOrderAfterTheDraftIsSaved()
    {
        var (db, type, speak) = await AtPhoneStepAsync();
        using var _db = db;
        var answer = new TurnAction { Action = TurnAction.ProvideField, Value = "03001234567" };
        answer.Also.Add(SaraOrder());

        await speak("03001234567 aur Sara ka order bhi", answer);

        var ctx = await ContextAsync(db);
        Assert.Equal("03001234567", ctx.PendingOrder!.Phone);
        Assert.Equal("Hina", ctx.PendingOrder.CustomerName);
        Assert.Single(ctx.ModelQueue);

        await type("yes");

        Assert.Equal(1, await db.Orders.CountAsync());
        ctx = await ContextAsync(db);
        Assert.Equal("Sara", ctx.PendingOrder!.CustomerName);
        Assert.Empty(ctx.ModelQueue);
    }

    [Fact]
    public async Task AYesAndANewOrderInOneNote_SavesTheDraft_ThenRunsTheNewOrder()
    {
        var (db, type, speak) = await AtPhoneStepAsync();
        using var _db = db;
        await type("03001234567");
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await SessionAsync(db)).State);
        var answer = new TurnAction { Action = TurnAction.ConfirmAction };
        answer.Also.Add(SaraOrder());

        await speak("haan, aur Sara ka order bhi", answer);

        Assert.Equal(1, await db.Orders.CountAsync());
        var ctx = await ContextAsync(db);
        Assert.Equal("Sara", ctx.PendingOrder!.CustomerName);
        Assert.Empty(ctx.ModelQueue);
    }

    [Theory]
    [InlineData("pakka kar dijiye")]
    [InlineData("haan, lekin address badlo")]
    public async Task AModelReadConfirm_NeverSavesTheDraft_ItShowsItAgainForATap(string transcript)
    {
        var (db, type, speak) = await AtPhoneStepAsync();
        using var _db = db;
        await type("03001234567");

        await speak(transcript, new TurnAction { Action = TurnAction.ConfirmAction });

        Assert.Equal(0, await db.Orders.CountAsync());
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await SessionAsync(db)).State);
        Assert.Contains(_sent, m => m.Contains("Confirm order"));
    }
}

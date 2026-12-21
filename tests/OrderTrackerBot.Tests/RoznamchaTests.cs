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
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Tests.Confirmation;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>
/// A real Pakistani roznamcha: the date is written once in the page header, row date cells are blank, amounts end in "/-",
/// آمدن (money in) is one half of the page and خرچ (money out) the other.
/// </summary>
public class RoznamchaTests : IDisposable
{
    private const string Phone = "923001234567";
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly List<string> _sent = new();
    private readonly List<IReadOnlyList<string>> _buttons = new();

    public RoznamchaTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, buttons, _) => { _sent.Add(body); _buttons.Add(buttons); }).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", LooksLikeLedger = true });
        _ai.Setup(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading());
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
    }

    public void Dispose() => _dbFactory.Dispose();

    private static AiLedgerEntry Kharch(decimal amount, string note, string? date = null) => new() { Amount = amount, Note = note, Date = date, Confidence = 0.9 };
    private static AiLedgerEntry Aamdan(decimal amount, string note) => new() { Amount = amount, Note = note, Income = true, Confidence = 0.9 };

    [Fact]
    public void Blank_row_dates_take_the_header_date()
    {
        var reading = new AiPictureReading { PageDate = "30/11/26", Entries = { Kharch(40, "chai"), Kharch(130, "bijli"), Kharch(1550, "kiraya"), Kharch(60, "safai", "28/11") } };

        var steps = ConversationEngine.BuildLedgerSteps(reading, Now);

        Assert.Equal(new[] { "expense 40 chai on 30/11/2026", "expense 130 bijli on 30/11/2026", "expense 1550 kiraya on 30/11/2026", "expense 60 safai on 28/11/2026" }, steps.Select(s => s.Step));
        Assert.DoesNotContain(steps, s => s.Doubtful);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("31/02/26")]
    public void No_usable_date_anywhere_is_today_in_pakistan_and_not_marked_per_row(string? pageDate)
    {
        var lateUtc = new DateTime(2026, 12, 17, 20, 0, 0, DateTimeKind.Utc);   // already 18 December in Pakistan
        var reading = new AiPictureReading { PageDate = pageDate, Entries = { Kharch(40, "chai") } };

        var step = Assert.Single(ConversationEngine.BuildLedgerSteps(reading, lateUtc));

        Assert.Equal("expense 40 chai on 18/12/2026", step.Step);
        // The list states the date once at the top; it does not mark every row.
        Assert.False(step.Doubtful);
    }

    [Fact]
    public void A_row_date_that_is_written_but_impossible_is_not_replaced_by_the_header()
    {
        var reading = new AiPictureReading { PageDate = "30/11/26", Entries = { Kharch(40, "chai", "31/02") } };

        Assert.Empty(ConversationEngine.BuildLedgerSteps(reading, Now));
    }

    private static readonly string[] Notes = { "chai", "petrol", "kiraya", "bijli", "maal" };

    [Fact]
    public void Money_in_rows_never_become_expenses_and_do_not_use_up_the_row_cap()
    {
        var reading = new AiPictureReading { PageDate = "30/11/26" };
        reading.Entries.AddRange(Enumerable.Range(1, 15).Select(i => Aamdan(1000 + i, "suit")));
        reading.Entries.AddRange(Enumerable.Range(1, 15).Select(i => Kharch(i, Notes[i % Notes.Length])));

        var steps = ConversationEngine.BuildLedgerSteps(reading, Now);

        Assert.Equal(Enumerable.Range(1, 15).Select(i => $"expense {i} {Notes[i % Notes.Length]} on 30/11/2026"), steps.Select(s => s.Step));
    }

    [Theory]
    [InlineData("۳۰/۱۱/۲۶")]
    [InlineData("٣٠/١١/٢٦")]
    public void Urdu_and_arabic_digits_are_a_date(string written)
    {
        Assert.True(ExpenseDates.TryResolve(written, Now, out var date));
        Assert.Equal(new DateTime(2026, 11, 30), date);
    }

    private sealed class OneAnswer(string content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData("\"40/-\"", 40)]
    [InlineData("\"130/-\"", 130)]
    [InlineData("\"1,550/-\"", 1550)]
    [InlineData("\"۱۳۰/-\"", 130)]
    [InlineData("\"Rs. 250 /=\"", 250)]
    [InlineData("130", 130)]
    [InlineData("\"40/- | 130/-\"", null)]   // two numbers: which one is the rupee total is not for the parser to guess
    [InlineData("\"30/11\"", null)]
    [InlineData("\"0/-\"", null)]
    public async Task Reader_takes_slash_amounts(string json, int? expected)
    {
        var content = "{\"page_date\":\"30/11/26\",\"entries\":[{\"column\":\"kharch\",\"date\":null,\"amount\":" + json + ",\"note\":\"chai\",\"confidence\":0.9}]}";
        var assistant = new OpenAiOrderAssistant(new HttpClient(new OneAnswer(content)), Options.Create(new OpenAiOptions { ApiKey = "k" }),
            NullLogger<OpenAiOrderAssistant>.Instance, new Mock<IIssueReporter>().Object);

        var reading = await assistant.ReadPictureAsync("ledger", new AiImageInput(new byte[] { 1 }, "image/jpeg", null));

        Assert.Equal((decimal?)expected, Assert.Single(reading!.Entries).Amount);
    }

    [Fact]
    public async Task Reader_keeps_the_header_date_and_both_full_columns()
    {
        var rows = Enumerable.Range(1, 15).Select(i => $"{{\"column\":\"aamdan\",\"amount\":{1000 + i}}}")
            .Concat(Enumerable.Range(1, 15).Select(i => $"{{\"column\":\"kharch\",\"amount\":{i}}}"));
        var assistant = new OpenAiOrderAssistant(new HttpClient(new OneAnswer("{\"page_date\":\"30/11/26\",\"entries\":[" + string.Join(",", rows) + "]}")),
            Options.Create(new OpenAiOptions { ApiKey = "k" }), NullLogger<OpenAiOrderAssistant>.Instance, new Mock<IIssueReporter>().Object);

        var reading = await assistant.ReadPictureAsync("ledger", new AiImageInput(new byte[] { 1 }, "image/jpeg", null));

        Assert.Equal("30/11/26", reading!.PageDate);
        Assert.Equal(15, reading.Entries.Count(e => e.Income));
        Assert.Equal(15, reading.Entries.Count(e => !e.Income));
    }

    private async Task<ConversationEngine> OnboardAsync(AppDbContext db)
    {
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(), media: _media.Object, features: new FeatureOptions { LedgerOcr = true, ShortcutButtons = false, ConfirmButtons = false, SuggestionButtons = false });
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha.collections", "Lawn Suit - 3500", "done" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        _sent.Clear();
        _buttons.Clear();
        return engine;
    }

    // The page from the live test. The header is yesterday, so the test does not age out of the 400-day window.
    private static AiPictureReading LivePage(string header) => new()
    {
        PageDate = header,
        Entries = { Aamdan(1550, "lawn suit"), Aamdan(900, "dupatta"), Kharch(40, "chai"), Kharch(130, "bijli"), Kharch(40, "chai") }
    };

    [Fact]
    public async Task Register_photo_offers_roznamcha_kharcha_and_order()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleImageMessageAsync(Phone, "page-1", null, default);

        Assert.Equal(new[] { "📒 Roznamcha", "💸 Kharcha", "🧾 Order mein" }, Assert.Single(_buttons));
    }

    [Fact]
    public async Task Unclear_photo_offers_product_order_and_kharcha()
    {
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleImageMessageAsync(Phone, "page-1", null, default);

        Assert.Equal(new[] { "📦 Naya product", "🧾 Order mein", "💸 Kharcha" }, Assert.Single(_buttons));
    }

    [Fact]
    public async Task Roznamcha_tap_previews_every_row_and_yes_saves_only_kharcha()
    {
        var yesterday = SellerClockToday().AddDays(-1);
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => LivePage(yesterday.ToString("dd/MM/yy", System.Globalization.CultureInfo.InvariantCulture)));
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleImageMessageAsync(Phone, "page-1", null, default);
        _sent.Clear();
        _buttons.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "📒 Roznamcha", default);

        var day = yesterday.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);
        var income = Assert.Single(_sent, m => m.Contains("Aamdan"));
        Assert.Contains("lawn suit", income);
        Assert.Contains("dupatta", income);
        Assert.Contains("save nahi", income);
        var preview = Assert.Single(_sent, m => m.Contains("Tarikh: " + day) && m.Contains("bijli") && m.Contains("Rs.130"));
        Assert.Contains("Rs.40", preview);
        Assert.DoesNotContain("lawn suit", preview);
        Assert.Equal("✅ Haan, save karein", Assert.Single(_buttons)[0]);
        Assert.Equal(0, await db.Expenses.CountAsync());

        await engine.HandleIncomingMessageAsync(Phone, "✅ Haan, save karein", default);

        Assert.Equal(new[] { 40m, 40m, 130m }, (await db.Expenses.Select(e => e.Amount).ToListAsync()).OrderBy(a => a));
    }

    [Fact]
    public async Task Kharcha_tap_on_a_register_reads_its_rows_not_one_bill()
    {
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => LivePage(""));
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleImageMessageAsync(Phone, "page-1", null, default);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "💸 Kharcha", default);

        _ai.Verify(a => a.ReadPictureAsync("expense", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(_sent, m => m.Contains("bijli"));
        Assert.DoesNotContain(_sent, m => m.Contains("Aamdan"));
    }

    [Fact]
    public async Task Kharcha_tap_on_an_unclear_photo_is_still_a_single_bill()
    {
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleImageMessageAsync(Phone, "bill-1", null, default);

        await engine.HandleIncomingMessageAsync(Phone, "💸 Kharcha", default);

        _ai.Verify(a => a.ReadPictureAsync("expense", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Once);
        _ai.Verify(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_page_with_only_money_in_rows_shows_them_and_parks_nothing()
    {
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new AiPictureReading { Entries = { Aamdan(1550, "lawn suit") } });
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleImageMessageAsync(Phone, "page-1", null, default);
        _sent.Clear();
        _buttons.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "📒 Roznamcha", default);

        Assert.Contains("lawn suit", Assert.Single(_sent));
        Assert.Empty(_buttons);
    }

    [Fact]
    public async Task With_model_first_on_a_register_page_still_gets_the_picker()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TurnAction { Action = TurnAction.RegisterPage });
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => LivePage(""));
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(), media: _media.Object,
            features: new FeatureOptions { LedgerOcr = true, ModelFirst = "on", AiFirst = "on" }, turn: turn.Object);

        await engine.HandleImageMessageAsync(Phone, "page-1", null, default);

        Assert.Contains(_buttons, b => b.SequenceEqual(new[] { "📒 Roznamcha", "💸 Kharcha", "🧾 Order mein" }));
        _ai.Verify(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(0, await db.Expenses.CountAsync());
        Assert.Equal(0, await db.Orders.CountAsync());

        // The tap is the label for the kept picture, also with the model on.
        await engine.HandleIncomingMessageAsync(Phone, "📒 Roznamcha", default);
        _ai.Verify(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // Live bug: with AI-first on, the tap's label went to the turn interpreter before the picture-label handler and was answered as small talk.
    private async Task<(ConversationEngine Engine, Mock<ITurnInterpreter> Turn)> RegisterPickerWithAiFirstAsync(AppDbContext db)
    {
        await OnboardAsync(db);
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TurnContext _, string _, AiImageInput? image, CancellationToken _) =>
                new TurnAction { Action = image is null ? TurnAction.HelpOrChat : TurnAction.RegisterPage });
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(), media: _media.Object,
            features: new FeatureOptions { LedgerOcr = true, ModelFirst = "on", AiFirst = "on" }, turn: turn.Object);
        await engine.HandleImageMessageAsync(Phone, "page-1", null, default);
        Assert.Contains(_buttons, b => b.SequenceEqual(new[] { "📒 Roznamcha", "💸 Kharcha", "🧾 Order mein" }));
        _sent.Clear();
        _buttons.Clear();
        return (engine, turn);
    }

    [Theory]
    [InlineData("📒 Roznamcha")]
    [InlineData("Roznamcha")]
    [InlineData("Hisaab")]
    [InlineData("📒 Hisaab / register")]
    [InlineData("Hisaab / register")]
    public async Task With_ai_first_on_a_roznamcha_tap_reads_the_ledger_and_is_not_small_talk(string tap)
    {
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => LivePage(""));
        using var db = _dbFactory.CreateContext();
        var (engine, turn) = await RegisterPickerWithAiFirstAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, tap, default);

        _ai.Verify(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Once);
        turn.Verify(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), null, It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(_sent, m => m.Contains("lawn suit"));
        Assert.Contains(_sent, m => m.Contains("bijli"));
        Assert.DoesNotContain(_sent, m => m.Contains("dukaan ka hisaab rakhta"));
    }

    [Fact]
    public async Task With_ai_first_on_the_kharcha_tap_reads_only_the_expense_rows()
    {
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => LivePage(""));
        using var db = _dbFactory.CreateContext();
        var (engine, turn) = await RegisterPickerWithAiFirstAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "💸 Kharcha", default);

        _ai.Verify(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Once);
        _ai.Verify(a => a.ReadPictureAsync("expense", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
        turn.Verify(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), null, It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(_sent, m => m.Contains("bijli"));
        Assert.DoesNotContain(_sent, m => m.Contains("lawn suit"));
    }

    [Fact]
    public async Task With_ai_first_on_the_order_tap_hits_the_register_guard()
    {
        using var db = _dbFactory.CreateContext();
        var (engine, turn) = await RegisterPickerWithAiFirstAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "🧾 Order mein", default);

        _ai.Verify(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Once);
        turn.Verify(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), null, It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(new[] { "📒 Roznamcha", "💸 Kharcha" }, Assert.Single(_buttons));
        Assert.Equal(0, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task Order_tap_on_a_register_asks_again_without_the_order_button()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleImageMessageAsync(Phone, "page-1", null, default);
        _buttons.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "🧾 Order mein", default);

        Assert.Equal(new[] { "📒 Roznamcha", "💸 Kharcha" }, Assert.Single(_buttons));
    }

    // ---- confirmation window, superseded Save, skipped rows, report parity ----

    private static string Dmy(DateTime d) => d.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Sends a register photo and taps Roznamcha: the rows now wait behind "✅ Haan, save karein".</summary>
    private async Task<ConversationEngine> ParkRegisterAsync(AppDbContext db, AiPictureReading reading)
    {
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(reading);
        var engine = await OnboardAsync(db);
        await engine.HandleImageMessageAsync(Phone, "page-1", null, default);
        await engine.HandleIncomingMessageAsync(Phone, "📒 Roznamcha", default);
        Assert.Equal("✅ Haan, save karein", _buttons[^1][0]);
        _sent.Clear();
        return engine;
    }

    private static async Task AgeParkedListAsync(AppDbContext db, TimeSpan age)
    {
        var session = await db.Sessions.FirstAsync();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.PendingVoiceParkedAt = DateTime.UtcNow - age;
        session.ContextJson = ctx.ToJson();
        await db.SaveChangesAsync();
    }

    private static AiPictureReading TwoRows(DateTime day) => new() { PageDate = Dmy(day), Entries = { Kharch(40, "chai"), Kharch(130, "bijli") } };

    [Fact]
    public async Task Ledger_save_still_works_36_minutes_later()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await ParkRegisterAsync(db, TwoRows(SellerClockToday()));
        await AgeParkedListAsync(db, TimeSpan.FromMinutes(36));

        await engine.HandleIncomingMessageAsync(Phone, "✅ Haan, save karein", default);

        Assert.Equal(new[] { 40m, 130m }, (await db.Expenses.Select(e => e.Amount).ToListAsync()).OrderBy(a => a));
    }

    [Fact]
    public async Task Ledger_save_after_the_window_saves_nothing_and_says_it_timed_out()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await ParkRegisterAsync(db, TwoRows(SellerClockToday()));
        await AgeParkedListAsync(db, TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));

        await engine.HandleIncomingMessageAsync(Phone, "✅ Haan, save karein", default);

        Assert.Equal(0, await db.Expenses.CountAsync());
        Assert.Contains(_sent, m => m.Contains("expire ho gayi hai") && m.Contains("dobara bhejein"));
        Assert.DoesNotContain(_sent, m => m.Contains("order badal"));
        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().FirstAsync()).State);
    }

    [Fact]
    public async Task Ledger_save_after_a_newer_entry_says_it_was_superseded_not_that_an_order_changed()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await ParkRegisterAsync(db, TwoRows(SellerClockToday()));
        var seller = await db.Sellers.FirstAsync();
        db.ActionLogs.Add(new ActionLog { SellerId = seller.Id, ActionType = ActionType.ExpenseAdded, PayloadJson = "{}" });
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "✅ Haan, save karein", default);

        Assert.Equal(0, await db.Expenses.CountAsync());
        Assert.Contains(_sent, m => m.Contains("naya kaam shuru ho gaya") && m.Contains("tasveer dobara bhejein"));
        Assert.DoesNotContain(_sent, m => m.Contains("order badal"));
    }

    [Fact]
    public void Rows_skipped_for_their_date_are_returned_with_the_reason_data()
    {
        var reading = new AiPictureReading
        {
            PageDate = "30/11/2026",
            Entries = { Kharch(40, "chai", "31/02"), Kharch(50, "safai", "18/12/2026"), Kharch(60, "purani", "01/01/2025"), Kharch(130, "bijli", "30/11/2026") }
        };
        var skipped = new List<string>();

        var steps = ConversationEngine.BuildLedgerSteps(reading, Now, skipped);

        Assert.Equal("expense 130 bijli on 30/11/2026", Assert.Single(steps).Step);
        Assert.Equal(new[] { "40 chai (31/02)", "50 safai (18/12/2026)", "60 purani (01/01/2025)" }, skipped);
    }

    [Fact]
    public async Task A_register_row_with_an_unusable_date_is_named_in_a_warning_before_the_save_list()
    {
        var reading = TwoRows(SellerClockToday());
        reading.Entries.Add(Kharch(75, "safai", "31/02"));
        using var db = _dbFactory.CreateContext();
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(reading);
        var engine = await OnboardAsync(db);
        await engine.HandleImageMessageAsync(Phone, "page-1", null, default);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "📒 Roznamcha", default);

        var warning = Assert.Single(_sent, m => m.Contains("chhor di gayin"));
        Assert.Contains("75 safai (31/02)", warning);
        Assert.Contains(_sent, m => m.Contains("Rs.130") && m.Contains("bijli"));
    }

    [Fact]
    public async Task Register_rows_text_expenses_and_the_daily_summary_and_monthly_net_agree()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await ParkRegisterAsync(db, TwoRows(SellerClockToday()));
        await engine.HandleIncomingMessageAsync(Phone, "✅ Haan, save karein", default);
        await engine.HandleIncomingMessageAsync(Phone, "expense 200 rent", default);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "aaj ka hisaab", default);
        Assert.Contains(_sent, m => m.Contains("Kharcha: Rs.370 (3 entries"));
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "monthly net", default);
        Assert.Contains(_sent, m => m.Contains("Kharcha: Rs.370 (3)"));
    }

    [Fact]
    public async Task A_register_dated_last_month_is_stored_on_its_own_day_and_reported_in_that_month()
    {
        var day = new DateTime(SellerClockToday().Year, SellerClockToday().Month, 1).AddDays(-16);   // the middle of last month, Pakistan time
        using var db = _dbFactory.CreateContext();
        var engine = await ParkRegisterAsync(db, TwoRows(day));

        await engine.HandleIncomingMessageAsync(Phone, "✅ Haan, save karein", default);

        var saved = await db.Expenses.AsNoTracking().ToListAsync();
        Assert.Equal(2, saved.Count);
        Assert.All(saved, e => Assert.Equal(day.AddHours(7), e.CreatedAt));   // noon Pakistan time, not today
        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "last month net", default);
        Assert.Contains(_sent, m => m.Contains("pichla maah") && m.Contains("Kharcha: Rs.170 (2)"));
        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "monthly net", default);
        Assert.DoesNotContain(_sent, m => m.Contains("Rs.170"));
    }

    private static DateTime SellerClockToday() => DateTime.UtcNow.AddHours(5).Date;
}

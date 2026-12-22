using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Tests.Confirmation;
using Xunit;

namespace OrderTrackerBot.Tests;

// P0 picture-intent acceptance tests (target behaviour). Opt-in: OTB_CONFIRM_ACCEPT=1, same switch as ConfirmationAcceptanceTests.
// Rule under test: a photo never becomes an expense / ledger import without the seller choosing that type, and nothing is saved before YES.
// Tests that fail today are the defects to fix; they are not weakened to pass.
public class PictureIntentAcceptanceTests : IDisposable
{
    private const string Phone = "923001234567";

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly List<string> _sent = new();

    public PictureIntentAcceptanceTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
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
        _sent.Clear();
        return engine;
    }

    private static string Day(int daysAgo) => DateTime.UtcNow.AddDays(-daysAgo).ToString("d/M/yyyy");

    private static AiPictureReading TwoLedgerRows()
    {
        var reading = new AiPictureReading();
        reading.Entries.Add(new AiLedgerEntry { Date = Day(1), Amount = 120, Note = "Dairy", Confidence = 0.9 });
        reading.Entries.Add(new AiLedgerEntry { Date = Day(2), Amount = 50, Note = "Sweets", Confidence = 0.9 });
        return reading;
    }

    private static AiPictureReading TwoProducts()
    {
        var reading = new AiPictureReading();
        reading.Products.Add(new AiPictureProduct { Name = "Chai", Price = 150, Confidence = 0.95 });
        reading.Products.Add(new AiPictureProduct { Name = "Paratha", Price = 120, Confidence = 0.95 });
        return reading;
    }

    // ---------------------------------------------------------------- product list photo

    [Fact]
    public async Task Product_list_photo_captioned_Products_is_read_as_products_not_expenses()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _ai.Setup(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(TwoProducts);
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AiPictureReading());

        await engine.HandleImageMessageAsync(Phone, "register-1", "Products");

        Assert.Equal(0, await db.Expenses.CountAsync());
        Assert.DoesNotContain(_sent, m => m.Contains("expense "));
        Assert.True(_sent.Any(m => m.Contains("Chai")), string.Join(" | ", _sent));

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(0, await db.Expenses.CountAsync());
        Assert.Equal(1, await db.Products.CountAsync(x => x.Name == "Chai" && x.Price == 150));
        Assert.Equal(1, await db.Products.CountAsync(x => x.Name == "Paratha" && x.Price == 120));
    }

    // ---------------------------------------------------------------- ledger photo

    [AcceptanceFact]
    public async Task Ledger_photo_captioned_Ledger_is_read_as_expenses_behind_yes()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(TwoLedgerRows);

        await engine.HandleImageMessageAsync(Phone, "register-1", "Ledger");

        Assert.Equal(0, await db.Expenses.CountAsync());   // shown, not saved
        Assert.Contains(_sent, m => m.Contains("expense 120 Dairy") && m.Contains("YES"));
    }

    // ---------------------------------------------------------------- caption Products on a register

    [AcceptanceFact]
    public async Task Caption_Products_on_a_register_never_parks_expense_rows_without_the_seller_choosing_ledger()
    {
        // Current code falls back to a ledger read when the product read is empty (LedgerFlowTests pins that fallback).
        // This test is the P0 target: the register is not parked as expenses unless the seller picks "Ledger".
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _ai.Setup(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AiPictureReading());
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(TwoLedgerRows);

        await engine.HandleImageMessageAsync(Phone, "register-1", "Products");

        Assert.DoesNotContain(_sent, m => m.Contains("expense 120 Dairy"));
        Assert.Equal(0, await db.Expenses.CountAsync());
    }

    // ---------------------------------------------------------------- ambiguous register, no caption

    [AcceptanceFact]
    public async Task Ambiguous_handwritten_register_without_caption_asks_which_type_and_does_not_guess()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(TwoLedgerRows);
        _ai.Setup(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(TwoProducts);

        await engine.HandleImageMessageAsync(Phone, "register-1", null);

        Assert.Equal(0, await db.Expenses.CountAsync());
        Assert.DoesNotContain(_sent, m => m.Contains("expense 120 Dairy") && m.Contains("YES"));
        Assert.Contains(_sent, m => m.Contains("Products") || m.Contains("products") || m.Contains("kharch") || m.Contains("Ledger"));
    }

    // ---------------------------------------------------------------- uncertain handwriting

    [AcceptanceFact]
    public async Task Uncertain_ledger_rows_are_marked_and_missing_amounts_are_never_invented()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var reading = new AiPictureReading();
        reading.Entries.Add(new AiLedgerEntry { Date = Day(1), Amount = null, Note = "smudged", Confidence = 0.2 });
        reading.Entries.Add(new AiLedgerEntry { Date = Day(2), Amount = 50, Note = "Sweets", Confidence = 0.4 });
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(reading);

        await engine.HandleImageMessageAsync(Phone, "register-1", "Ledger");

        Assert.DoesNotContain(_sent, m => m.Contains("smudged"));          // no amount, no row
        Assert.Contains(_sent, m => m.Contains("expense 50 Sweets"));
        Assert.Contains(_sent, m => m.Contains("?") || m.Contains("confirm") || m.Contains("check"));   // doubtful row is flagged
    }

    // ---------------------------------------------------------------- NO saves nothing

    [Fact]
    public async Task Ledger_photo_answered_NO_saves_nothing()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(TwoLedgerRows);
        await engine.HandleImageMessageAsync(Phone, "register-1", "Ledger");

        await engine.HandleIncomingMessageAsync(Phone, "no", default);

        Assert.Equal(0, await db.Expenses.CountAsync());
        Assert.Contains(OrderTrackerBot.Application.Templates.MessageTemplates.Get("voice-confirm.023"), _sent);
    }
}

using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>
/// A cash-book photo sent with the wrong type word ("Products") is read as a ledger on its own; if that finds nothing too, the other types are offered as taps.
/// as a ledger when one is chosen. The rows then save from one YES and the seller gets one reply, not one per row.
/// </summary>
public class LedgerFlowTests : IDisposable
{
    private const string Phone = "923001234567";

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly List<string> _sent = new();

    public LedgerFlowTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _media.Setup(m => m.DownloadAsync("register-1", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
    }

    public void Dispose() => _dbFactory.Dispose();

    private async Task<ConversationEngine> OnboardAsync(AppDbContext db)
    {
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, features: new FeatureOptions { LedgerOcr = true, ShortcutButtons = false, ConfirmButtons = false, SuggestionButtons = false });
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha.collections", "Lawn Suit - 3500", "done" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        _sent.Clear();
        return engine;
    }

    private static string Day(int daysAgo) => DateTime.UtcNow.AddDays(-daysAgo).ToString("d/M/yyyy");

    private static AiPictureReading TwoRows()
    {
        var reading = new AiPictureReading();
        reading.Entries.Add(new AiLedgerEntry { Date = Day(1), Amount = 120, Note = "Dairy", Confidence = 0.9 });
        reading.Entries.Add(new AiLedgerEntry { Date = Day(2), Amount = 50, Note = "Sweets", Confidence = 0.9 });
        return reading;
    }

    [Fact]
    public async Task Register_sent_as_Products_is_read_as_a_ledger_and_books_with_one_reply()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var productsBefore = await db.Products.CountAsync();   // onboarding adds the first product
        _ai.Setup(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AiPictureReading());
        _ai.Setup(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(TwoRows);

        await engine.HandleImageMessageAsync(Phone, "register-1", "Products");

        Assert.Equal(productsBefore, await db.Products.CountAsync());
        Assert.Equal(0, await db.Expenses.CountAsync());                             // shown, not saved
        Assert.Contains(_sent, m => m.Contains("hisaab ka register"));               // says what it saw
        Assert.Contains(_sent, m => m.Contains("YES") && m.Contains("Dairy") && m.Contains("Rs.120") && m.Contains("Sweets") && m.Contains("Rs.50"));
        Assert.DoesNotContain(_sent, m => m.Contains("kuch save nahi kiya"));        // no failure message first

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        Assert.Equal(2, await db.Expenses.CountAsync());
        var summary = Assert.Single(_sent, m => m.Contains("2 kharche save ho gaye"));
        Assert.Contains("Dairy", summary);
        Assert.Contains("Sweets", summary);
        Assert.Single(_sent, m => m.Contains("Kharcha note"));                        // the rows are only in the summary: no per-row replies
    }

    [Fact]
    public async Task When_the_ledger_read_also_finds_nothing_the_other_types_are_offered_and_one_tap_re_reads_the_picture()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var productsBefore = await db.Products.CountAsync();
        _ai.Setup(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AiPictureReading());
        _ai.SetupSequence(a => a.ReadPictureAsync("ledger", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading())     // the automatic try after "Products" fails
            .ReturnsAsync(TwoRows);                   // the seller's tap

        await engine.HandleImageMessageAsync(Phone, "register-1", "Products");

        Assert.Equal(productsBefore, await db.Products.CountAsync());
        Assert.Equal(0, await db.Expenses.CountAsync());
        Assert.Contains(_sent, m => m.Contains("kuch save nahi kiya"));              // the failure reply
        Assert.Contains(_sent, m => m.Contains("dobara parh leta hoon"));            // the retry question with the other types

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "ledger", default);
        Assert.Equal(0, await db.Expenses.CountAsync());
        Assert.Contains(_sent, m => m.Contains("YES") && m.Contains("Dairy") && m.Contains("Rs.120"));

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(2, await db.Expenses.CountAsync());
    }
}

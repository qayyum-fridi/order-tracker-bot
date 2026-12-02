using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Infrastructure.WhatsApp;
using Xunit;

namespace OrderTrackerBot.Tests;

// The MVP guarantee: a confirmed order is saved once, however often the YES is repeated, redelivered or overlapped.
// Each message is handled with its own DbContext and engine, as in production (one scope per webhook message).
public class ExactlyOnceConfirmationTests : IDisposable
{
    private const string Phone = "923007770001";
    private const int StartStock = 10;

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();
    private readonly ServiceProvider _services;
    private readonly WebhookMessageGate _gate;
    private readonly WebhookInbox _inbox;

    public ExactlyOnceConfirmationTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                IsOrderAttempt = true,
                Order = new AiOrderDraft
                {
                    CustomerName = "Sara",
                    Phone = "03009876543",
                    Address = "Gulberg Lahore",
                    Items = { new AiOrderItemDraft { ProductName = "Shirt", MatchedCatalogProductName = "Shirt", Quantity = 1 } }
                }
            });

        var services = new ServiceCollection();
        services.AddScoped<IAppDbContext>(_ => _dbFactory.CreateContext());
        _services = services.BuildServiceProvider();
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        _gate = new WebhookMessageGate(scopes);
        _inbox = new WebhookInbox(scopes, new WebhookWorkQueue());
    }

    public void Dispose()
    {
        _services.Dispose();
        _dbFactory.Dispose();
    }

    private ConversationEngine NewEngine(AppDbContext db) => new(db, _ai.Object, _sender.Object, _founderAlerts.Object);

    /// <summary>An onboarded seller with one draft shown, waiting for YES, and Shirt stock tracked at <see cref="StartStock"/>.</summary>
    private async Task ShowDraftAsync()
    {
        using var db = _dbFactory.CreateContext();
        var engine = NewEngine(db);
        foreach (var step in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "skip", "Shirt - 1800", "done" })
            await engine.HandleIncomingMessageAsync(Phone, step, default);
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03009876543, Gulberg Lahore", default);
        (await db.Products.SingleAsync(p => p.Name == "Shirt")).StockQty = StartStock;
        await db.SaveChangesAsync();
    }

    /// <summary>One webhook message through the gate, the way the worker runs it. False = dropped as already processed.</summary>
    private Task<bool> DeliverAsync(string messageId, string text) =>
        _gate.RunOnceAsync(Phone, messageId, async () =>
        {
            using var db = _dbFactory.CreateContext();
            await NewEngine(db).HandleIncomingMessageAsync(Phone, text, default);
        }, default);

    private async Task AssertOneOrderOneStockDeductionAsync()
    {
        using var db = _dbFactory.CreateContext();
        Assert.Equal(1, await db.Orders.CountAsync());
        Assert.Equal(1, await db.OrderItems.CountAsync());
        Assert.Equal(StartStock - 1, (await db.Products.SingleAsync(p => p.Name == "Shirt")).StockQty);
    }

    [Fact] // 070
    public async Task The_same_confirmation_message_id_delivered_twice_saves_one_order_and_deducts_stock_once()
    {
        await ShowDraftAsync();

        Assert.True(await DeliverAsync("wamid.yes", "yes"));
        Assert.False(await DeliverAsync("wamid.yes", "yes"));

        await AssertOneOrderOneStockDeductionAsync();
    }

    [Fact] // 087, 285
    public async Task Two_overlapping_yes_messages_save_one_order()
    {
        await ShowDraftAsync();

        await Task.WhenAll(DeliverAsync("wamid.a", "yes"), DeliverAsync("wamid.b", "yes"));

        await AssertOneOrderOneStockDeductionAsync();
    }

    [Fact] // 071, 104
    public async Task A_new_message_id_with_yes_after_the_order_is_saved_creates_nothing()
    {
        await ShowDraftAsync();
        Assert.True(await DeliverAsync("wamid.1", "yes"));

        Assert.True(await DeliverAsync("wamid.2", "yes"));
        Assert.True(await DeliverAsync("wamid.3", "haan"));

        await AssertOneOrderOneStockDeductionAsync();
    }

    [Fact] // 190
    public async Task A_message_whose_order_committed_but_whose_row_was_not_closed_is_not_run_again_after_a_restart()
    {
        await ShowDraftAsync();
        await _inbox.AcceptAsync(new WebhookMessage("wamid.yes", WebhookMessageKind.Text, Phone, Text: "yes"));
        Assert.True(await DeliverAsync("wamid.yes", "yes")); // order committed; the crash comes before CompleteAsync

        var told = new List<string>();
        var (requeued, interrupted) = await _inbox.RecoverAsync(m => { told.Add(m.Id); return Task.CompletedTask; });

        Assert.Equal(0, requeued);
        Assert.Equal(1, interrupted);
        Assert.Equal(new[] { "wamid.yes" }, told);
        await AssertOneOrderOneStockDeductionAsync();
    }
}

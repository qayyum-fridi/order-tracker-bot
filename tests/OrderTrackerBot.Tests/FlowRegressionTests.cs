using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

// Found by the real-shop simulation (RealShopSimulationTests): three flow gaps that did not need the AI to show up.
public class FlowRegressionTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();
    private readonly List<string> _replies = new();

    public FlowRegressionTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _replies.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _replies.Add(b)).Returns(Task.CompletedTask);
    }

    private async Task<(ConversationEngine Engine, AppDbContext Db)> ShopAsync(int pendingOrders)
    {
        var db = _dbFactory.CreateContext();
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object);
        foreach (var step in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "skip", "Shirt - 1800", "done" })
            await engine.HandleIncomingMessageAsync(Phone, step, default);
        var seller = await db.Sellers.FirstAsync();
        var customer = new Customer { SellerId = seller.Id, Name = "Sara", Phone = "03001112222" };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        for (var i = 0; i < pendingOrders; i++)
            db.Orders.Add(new Order { SellerId = seller.Id, CustomerId = customer.Id, Subtotal = 1800, Total = 1800 });
        await db.SaveChangesAsync();
        _replies.Clear();
        return (engine, db);
    }

    [Fact]
    public async Task TypedCommand_AtACancelQuestion_RunsInsteadOfBeingReadAsNo()
    {
        var (engine, db) = await ShopAsync(2);
        using var _ = db;
        var ids = await db.Orders.OrderBy(o => o.Id).Select(o => o.Id).ToListAsync();

        await engine.HandleIncomingMessageAsync(Phone, $"cancel order {ids[0]}", default);
        await engine.HandleIncomingMessageAsync(Phone, $"mark #{ids[1]} shipped", default);

        db.ChangeTracker.Clear();
        Assert.Equal(OrderStatus.Shipped, (await db.Orders.FindAsync(ids[1]))!.Status);
        Assert.Equal(OrderStatus.Pending, (await db.Orders.FindAsync(ids[0]))!.Status); // the cancel was never confirmed
        Assert.DoesNotContain(_replies, r => r.Contains("cancel nahi kiya"));
    }

    [Fact]
    public async Task MarkShipped_OnAnAlreadyShippedOrder_SaysSo_AndKeepsItsShippedTime()
    {
        var (engine, db) = await ShopAsync(1);
        using var _ = db;
        var id = await db.Orders.Select(o => o.Id).FirstAsync();
        await engine.HandleIncomingMessageAsync(Phone, $"mark #{id} shipped", default);
        db.ChangeTracker.Clear();
        var shippedAt = (await db.Orders.FindAsync(id))!.ShippedAt;
        var logs = await db.ActionLogs.CountAsync();
        _replies.Clear();

        await engine.HandleIncomingMessageAsync(Phone, $"mark #{id} shipped", default);

        db.ChangeTracker.Clear();
        Assert.Contains(_replies, r => r.Contains("pehle se"));
        Assert.Equal(shippedAt, (await db.Orders.FindAsync(id))!.ShippedAt);
        Assert.Equal(logs, await db.ActionLogs.CountAsync());
    }

    [Fact]
    public async Task OrderLines_ForTheSameProduct_AreOneLineWithTheSummedQuantity()
    {
        var (engine, db) = await ShopAsync(0);
        using var _ = db;
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order", IsOrderAttempt = true,
                Order = new AiOrderDraft
                {
                    CustomerName = "Hina", Phone = "03021112222",
                    Items =
                    {
                        new AiOrderItemDraft { ProductName = "Shirt", Quantity = 2, MatchedCatalogProductName = "Shirt" },
                        new AiOrderItemDraft { ProductName = "shirt", Quantity = 1, MatchedCatalogProductName = "Shirt" },
                    }
                }
            });

        await engine.HandleIncomingMessageAsync(Phone, "Hina 2 Shirt aur 1 shirt, 0302-1112222", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        var order = await db.Orders.Include(o => o.Items).OrderByDescending(o => o.Id).FirstAsync(o => o.Customer!.Name == "Hina");
        var line = Assert.Single(order.Items);
        Assert.Equal(3, line.Quantity);
    }

    [Fact]
    public async Task Order_WithNoNameAndNoPhone_IsSavedAsWalkIn_WithoutAskingForThem()
    {
        var (engine, db) = await ShopAsync(0);
        using var _ = db;
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order", IsOrderAttempt = true,
                Order = new AiOrderDraft { Items = { new AiOrderItemDraft { ProductName = "Shirt", Quantity = 2, MatchedCatalogProductName = "Shirt" } } }
            });

        await engine.HandleIncomingMessageAsync(Phone, "2 shirt ka order bana do", default);
        Assert.DoesNotContain(_replies, r => r.Contains("Customer ka naam kya hai") || r.Contains("phone number"));
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        var order = await db.Orders.Include(o => o.Customer).Include(o => o.Items).SingleAsync();
        Assert.Equal("Walk-in", order.Customer!.Name);
        Assert.Equal(3600m, order.Subtotal);
    }

    public void Dispose() => _dbFactory.Dispose();
}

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

// Daily shop jobs said in own words: settling a buyer's udhaar across orders, returns restoring stock, restock / price with before-after, udhaar list.
public class DailyShopOperationsTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private readonly Dictionary<string, TurnAction> _model = new();
    private int _hassanOld, _hassanNew, _alyOrder;

    public void Dispose() => _dbFactory.Dispose();

    private async Task<(AppDbContext Db, Func<string, Task> Say)> ShopAsync()
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", BusinessType = "Clothing", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        var suit = new Product { SellerId = seller.Id, Name = "Lawn Suit", Price = 5000, StockQty = 10 };
        db.Products.Add(suit);
        var hassan = new Customer { SellerId = seller.Id, Name = "Hassan", Phone = "03001111111" };
        var aly = new Customer { SellerId = seller.Id, Name = "Aly", Phone = "03002222222" };
        db.Customers.AddRange(hassan, aly);
        await db.SaveChangesAsync();
        Order Make(Customer c, int hoursAgo, decimal total, decimal paid, int qty)
        {
            var o = new Order { SellerId = seller.Id, CustomerId = c.Id, CreatedAt = DateTime.UtcNow.AddHours(-hoursAgo), Subtotal = total, Total = total, AmountPaid = paid };
            o.Items.Add(new OrderItem { ProductId = suit.Id, ProductNameSnapshot = "Lawn Suit", UnitPrice = total / qty, Quantity = qty });
            db.Orders.Add(o);
            return o;
        }
        var old = Make(hassan, 30, 2000, 1000, 1);     // 1000 left
        var recent = Make(hassan, 5, 3000, 0, 1);      // 3000 left
        var other = Make(aly, 4, 4000, 0, 2);
        await db.SaveChangesAsync();
        (_hassanOld, _hassanNew, _alyOrder) = (old.Id, recent.Id, other.Id);

        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        var older = new Mock<IAiOrderAssistant>();
        older.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TurnContext _, string text, AiImageInput? _, CancellationToken _) => _model.GetValueOrDefault(text));
        var features = new FeatureOptions { ModelFirst = "on", MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false };
        return (db, async message =>
        {
            var engine = new ConversationEngine(db, older.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), features: features, turn: turn.Object);
            await engine.HandleIncomingMessageAsync(Phone, message, default);
        });
    }

    private void Has(Func<string, bool> p) => Assert.True(_sent.Any(p), string.Join("\n---\n", _sent));

    private static Task<Order> Reload(AppDbContext db, int id) => db.Orders.AsNoTracking().SingleAsync(o => o.Id == id);

    [Fact]
    public async Task UdhaarClear_SettlesEveryOpenOrderOfTheBuyer_AfterYes()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        _model["Hassan ka udhaar clear kar do"] = new TurnAction { Action = TurnAction.RecordPayment, CustomerName = "Hassan", PaidInFull = true };

        await say("Hassan ka udhaar clear kar do");
        Assert.Contains(_sent, m => m.Contains("Hassan") && m.Contains("2 open orders") && m.Contains("4,000"));
        Assert.NotEqual(PaymentStatus.Paid, (await Reload(db, _hassanOld)).PaymentStatus);   // nothing before YES

        await say("yes");
        Assert.Equal(PaymentStatus.Paid, (await Reload(db, _hassanOld)).PaymentStatus);
        Assert.Equal(PaymentStatus.Paid, (await Reload(db, _hassanNew)).PaymentStatus);
        Assert.Equal(PaymentStatus.Unpaid, (await Reload(db, _alyOrder)).PaymentStatus);
        Assert.Contains(_sent, m => m.Contains("2 orders") && m.Contains("4,000"));
    }

    [Fact]
    public async Task AajKaHisaab_DoesNotSuggestTheDrawer_WhichIsCutFromTheMvp()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;

        await say("aaj ka hisaab");

        Has(m => m.Contains("Kharcha: koi nahi"));   // the day summary itself was sent
        Assert.DoesNotContain(_sent, m => m.Contains("drawer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PartPayment_IsAppliedToTheOldestOrderFirst()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        _model["Hassan ne 2500 de diye"] = new TurnAction { Action = TurnAction.RecordPayment, CustomerName = "Hassan", Amount = 2500 };

        await say("Hassan ne 2500 de diye");
        Assert.Contains(_sent, m => m.Contains("2,500") && m.Contains("1,500"));   // amount and what is left after it
        await say("yes");

        var old = await Reload(db, _hassanOld);
        var recent = await Reload(db, _hassanNew);
        Assert.Equal(PaymentStatus.Paid, old.PaymentStatus);
        Assert.Equal(1500, recent.AmountPaid);
        Assert.Equal(PaymentStatus.Unpaid, recent.PaymentStatus);
    }

    [Fact]
    public async Task MoreThanTheBuyerOwes_ChangesNothing_AndSaysWhatToType()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        _model["Hassan ne 9000 de diye"] = new TurnAction { Action = TurnAction.RecordPayment, CustomerName = "Hassan", Amount = 9000 };

        await say("Hassan ne 9000 de diye");
        Assert.Contains(_sent, m => m.Contains("4,000") && m.Contains("udhaar clear"));
        Assert.Equal(1000, (await Reload(db, _hassanOld)).AmountPaid);
        Assert.Equal(0, (await Reload(db, _hassanNew)).AmountPaid);
    }

    [Fact]
    public async Task NoToTheSettlement_ChangesNothing()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        _model["Hassan ka udhaar clear kar do"] = new TurnAction { Action = TurnAction.RecordPayment, CustomerName = "Hassan", PaidInFull = true };
        await say("Hassan ka udhaar clear kar do");
        await say("no");
        Assert.Equal(1000, (await Reload(db, _hassanOld)).AmountPaid);
        Assert.Equal(0, (await Reload(db, _hassanNew)).AmountPaid);
    }

    [Fact]
    public async Task Return_RestoresStock_AfterYes()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        _model["Aly ka order wapis aa gaya"] = new TurnAction { Action = TurnAction.UpdateStatus, Status = "returned", CustomerName = "Aly" };
        (await db.Orders.SingleAsync(o => o.Id == _alyOrder)).Status = OrderStatus.Shipped;   // only a shipped / delivered order can come back
        await db.SaveChangesAsync();
        var before = (await db.Products.AsNoTracking().SingleAsync()).StockQty;

        await say("Aly ka order wapis aa gaya");
        Assert.Equal(before, (await db.Products.AsNoTracking().SingleAsync()).StockQty);   // nothing before YES
        await say("yes");

        Assert.Equal(OrderStatus.Returned, (await Reload(db, _alyOrder)).Status);
        Assert.Equal(before + 2, (await db.Products.AsNoTracking().SingleAsync()).StockQty);
    }

    [Fact]
    public async Task Restock_ShowsBeforeAndAfter_AndWaitsForYes()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        _model["Lawn Suit ke 15 piece aur stock mein dal do"] = new TurnAction { Action = TurnAction.AddStock, Products = { new AiNewProduct { Name = "Lawn Suit", Stock = 15 } } };

        await say("Lawn Suit ke 15 piece aur stock mein dal do");
        Assert.Contains(_sent, m => m.Contains("10") && m.Contains("25"));
        Assert.Equal(10, (await db.Products.AsNoTracking().SingleAsync()).StockQty);
        await say("yes");
        Assert.Equal(25, (await db.Products.AsNoTracking().SingleAsync()).StockQty);
    }

    [Fact]
    public async Task Restock_Declined_LeavesStockAlone()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        _model["Lawn Suit ke 15 piece aur stock mein dal do"] = new TurnAction { Action = TurnAction.AddStock, Products = { new AiNewProduct { Name = "Lawn Suit", Stock = 15 } } };
        await say("Lawn Suit ke 15 piece aur stock mein dal do");
        await say("no");
        Assert.Equal(10, (await db.Products.AsNoTracking().SingleAsync()).StockQty);
    }

    [Fact]
    public async Task PriceChange_ShowsOldAndNew_AndWaitsForYes()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        _model["Lawn Suit ki nayi price 4800 kar do"] = new TurnAction { Action = TurnAction.EditProduct, Products = { new AiNewProduct { Name = "Lawn Suit", Price = 4800 } } };

        await say("Lawn Suit ki nayi price 4800 kar do");
        Has(m => m.Contains("5,000") && m.Contains("4,800"));
        Assert.Equal(5000, (await db.Products.AsNoTracking().SingleAsync()).Price);
        await say("yes");
        Assert.Equal(4800, (await db.Products.AsNoTracking().SingleAsync()).Price);
    }

    [Fact]
    public async Task UdhaarList_ShowsEachBuyersBalance_AndTheTotal()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;

        await say("udhaar list");
        Has(m => m.Contains("Hassan") && m.Contains("4,000") && m.Contains("Aly") && m.Contains("udhaar clear kar do"));
        Assert.Contains(_sent, m => m.Contains("8,000"));   // 1000 + 3000 + 4000 receivable
    }

    [Fact]
    public async Task LowStock_ListsOnlyItemsWithThreeOrFewerLeft()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        db.Products.Add(new Product { SellerId = (await db.Sellers.SingleAsync()).Id, Name = "Smart Watch", Price = 9000, StockQty = 2 });
        await db.SaveChangesAsync();

        await say("kam stock");
        Has(m => m.Contains("Smart Watch") && !m.Contains("Lawn Suit"));
    }

    [Fact]
    public async Task LowStock_WithNothingLow_SaysSoAndWhatToType()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        await say("low stock");
        Has(m => m.Contains("kam stock mein nahi") && m.Contains("\"stock\""));
    }
}

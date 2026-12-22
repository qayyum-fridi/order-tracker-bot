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

// Damaged stock and delivery charge said in own words: the model picks the action, nothing changes before YES, unsaid figures are never used.
public class LossAndDeliveryByModelTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private readonly Dictionary<string, TurnAction> _model = new();
    private int _saraOrder, _shippedOrder;

    public void Dispose() => _dbFactory.Dispose();

    private async Task<(AppDbContext Db, Func<string, Task> Say)> ShopAsync(bool discounts = false)
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", BusinessType = "Clothing", OnboardingComplete = true,
            DefaultDeliveryCharge = 150, Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        var sara = new Customer { SellerId = seller.Id, Name = "Sara Khan", Phone = "03004445566" };
        var bilal = new Customer { SellerId = seller.Id, Name = "Bilal Ahmed", Phone = "03215557788" };
        db.Customers.AddRange(sara, bilal);
        db.Products.Add(new Product { SellerId = seller.Id, Name = "Frock", Price = 1800, CostPrice = 1000, StockQty = 10, IsActive = true });
        await db.SaveChangesAsync();
        var pending = new Order { SellerId = seller.Id, CustomerId = sara.Id, Status = OrderStatus.Pending, Subtotal = 4000, Total = 4000 };
        var shipped = new Order { SellerId = seller.Id, CustomerId = bilal.Id, Status = OrderStatus.Shipped, Subtotal = 3000, Total = 3000 };
        foreach (var o in new[] { pending, shipped }) o.Items.Add(new OrderItem { ProductNameSnapshot = "Lawn Suit", UnitPrice = o.Total, Quantity = 1 });
        db.Orders.AddRange(pending, shipped);
        await db.SaveChangesAsync();
        (_saraOrder, _shippedOrder) = (pending.Id, shipped.Id);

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
        var features = new FeatureOptions { ModelFirst = "on", MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false, Discounts = discounts };

        return (db, async message =>
        {
            var engine = new ConversationEngine(db, older.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), features: features, turn: turn.Object);
            await engine.HandleIncomingMessageAsync(Phone, message, default);
        });
    }

    private static TurnAction Loss(int pieces) => new() { Action = TurnAction.RecordLoss, Products = [new AiNewProduct { Name = "Frock", Stock = pieces }], Value = "damaged" };

    [Fact]
    public async Task DamagedStock_AsksYes_ThenWritesItOff()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        const string text = "meri 2 Frock paani mein bheeg ke bekaar ho gayin";
        _model[text] = Loss(2);

        await say(text);
        Assert.Contains(MessageTemplates.Get("model-loss.001", 2, "Frock"), _sent);
        Assert.Empty(await db.Losses.ToListAsync());

        await say("yes");
        Assert.Equal(2, (await db.Losses.SingleAsync()).Quantity);
        Assert.Equal(8, (await db.Products.AsNoTracking().SingleAsync()).StockQty);
    }

    [Fact]
    public async Task ALossCountTheSellerNeverSaid_IsNotWritten()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        const string text = "meri Frock paani mein bheeg ke bekaar ho gayin";
        _model[text] = Loss(7);

        await say(text);
        await say("yes");

        Assert.Empty(await db.Losses.ToListAsync());
    }

    [Theory]
    [InlineData("godown ginne ke baad Frock sirf 4 nikli hain", 4, "set", 4)]
    [InlineData("Frock ki ginti mein se 3 ghata dena", 3, "reduce", 7)]
    public async Task AStockCorrection_AsksYes_ThenOverwritesOrReduces_NeverAdds(string text, int figure, string value, int expected)
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        _model[text] = new TurnAction { Action = TurnAction.SetStock, Products = [new AiNewProduct { Name = "Frock", Stock = figure }], Value = value };

        await say(text);
        Assert.Contains(MessageTemplates.Get("model-stock.001", "Frock", "10", expected), _sent);
        Assert.Equal(10, (await db.Products.AsNoTracking().SingleAsync()).StockQty);
        await say("yes");

        Assert.Equal(expected, (await db.Products.AsNoTracking().SingleAsync()).StockQty);
    }

    [Theory]
    [InlineData("Sara wale parcel pe 400 ki chhoot de do", 400, null, 3600)]
    [InlineData("Sara wale parcel pe 10 feesad chhoot de do", null, 10, 3600)]
    public async Task ADiscountOnACustomersOrder_AsksYes_AndUndoTakesItOff(string text, int? rupees, int? percent, int total)
    {
        var (db, say) = await ShopAsync(discounts: true);
        using var _ = db;
        _model[text] = new TurnAction { Action = TurnAction.EditOrder, CustomerName = "Sara", OrderEdits = [new AiOrderEdit { Op = "discount", Price = rupees, Quantity = percent }] };

        await say(text);
        Assert.Equal(4000, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == _saraOrder)).Total);
        await say("yes");
        Assert.Equal(total, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == _saraOrder)).Total);
        await say("done");
        await say("undo");

        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == _saraOrder);
        Assert.Equal(4000, order.Total);
        Assert.Null(order.DiscountCode);
    }

    [Fact]
    public async Task ADiscountOnACustomersOrder_WithDiscountsOff_IsRefusedAndTheTotalStays()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        const string text = "Sara wale parcel pe 400 ki chhoot de do";
        _model[text] = new TurnAction { Action = TurnAction.EditOrder, CustomerName = "Sara", OrderEdits = [new AiOrderEdit { Op = "discount", Price = 400 }] };

        await say(text);
        Assert.Contains(_sent, t => t.Contains(MessageTemplates.Get("feature.inactive")));
        await say("yes");

        Assert.Equal(4000, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == _saraOrder)).Total);
    }

    [Fact]
    public async Task UsualDeliveryCharge_ChangesOnlyAfterYes()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        const string text = "ab se har naye parcel pe 250 lena hai bhejne ka";
        _model[text] = new TurnAction { Action = TurnAction.SetDelivery, Amount = 250 };

        await say(text);
        Assert.Equal(150, (await db.Sellers.AsNoTracking().SingleAsync()).DefaultDeliveryCharge);
        await say("yes");

        Assert.Equal(250, (await db.Sellers.AsNoTracking().SingleAsync()).DefaultDeliveryCharge);
    }

    [Fact]
    public async Task ACustomersDeliveryCharge_ChangesTheirOrder_NotTheUsualOne()
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        const string text = "Sara wale parcel ka bhejne ka kharcha 300 lagana";
        _model[text] = new TurnAction { Action = TurnAction.SetDelivery, CustomerName = "Sara", Amount = 300 };

        await say(text);
        await say("yes");

        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == _saraOrder);
        Assert.Equal(300, order.DeliveryCharge);
        Assert.Equal(4300, order.Total);
        Assert.Equal(150, (await db.Sellers.AsNoTracking().SingleAsync()).DefaultDeliveryCharge);
    }

    [Theory]
    [InlineData("Bilal wale parcel ka bhejne ka kharcha 300 lagana", "Bilal", 300)]   // already shipped
    [InlineData("Hamza wale parcel ka bhejne ka kharcha 300 lagana", "Hamza", 300)]   // no such customer
    [InlineData("Sara wale parcel ka bhejne ka kharcha lagana", "Sara", 300)]         // no figure said
    [InlineData("bhejne ka kharcha badal dena", null, 0)]                             // free was not said
    public async Task ADeliveryChangeThatCannotBeTrusted_ChangesNothing(string text, string? customer, int amount)
    {
        var (db, say) = await ShopAsync();
        using var _ = db;
        _model[text] = new TurnAction { Action = TurnAction.SetDelivery, CustomerName = customer, Amount = amount };

        await say(text);
        await say("yes");

        Assert.Equal(150, (await db.Sellers.AsNoTracking().SingleAsync()).DefaultDeliveryCharge);
        Assert.All(await db.Orders.AsNoTracking().ToListAsync(), o => Assert.Equal(0, o.DeliveryCharge));
    }
}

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

/// <summary>Screens from the UI mockup that were added in the "match mockup + tech doc" pass.</summary>
public class MockupFeatureTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly List<string> _sent = new();
    private readonly List<(string Body, IReadOnlyList<string> Buttons)> _buttons = new();

    public MockupFeatureTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text))
            .Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, buttons, _) => { _buttons.Add((body, buttons)); _sent.Add(body); })
            .Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body))
            .Returns(Task.CompletedTask);
    }

    public void Dispose() => _dbFactory.Dispose();

    private ConversationEngine Engine(AppDbContext db, BillingOptions? billing = null) =>
        new(db, _ai.Object, _sender.Object, _founderAlerts.Object, billing, _media.Object, features: new FeatureOptions { Discounts = true, Loyalty = true, ShortcutButtons = false, ConfirmButtons = false, SuggestionButtons = false });

    // The production setup asks the kind of shop as taps (appsettings: Features:IndustryQuestion).
    private static readonly FeatureOptions IndustryFeatures = new() { ShortcutButtons = false, IndustryQuestion = true };

    private ConversationEngine IndustryEngine(AppDbContext db) =>
        new(db, _ai.Object, _sender.Object, _founderAlerts.Object, null, _media.Object, features: IndustryFeatures);

    private async Task<ConversationEngine> OnboardAsync(AppDbContext db, BillingOptions? billing = null, params string[] products)
    {
        var engine = Engine(db, billing);
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha.collections" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        foreach (var p in products.Length == 0 ? new[] { "Lawn Suit - 3500", "Shirt - 1800" } : products)
            await engine.HandleIncomingMessageAsync(Phone, p, default);
        await engine.HandleIncomingMessageAsync(Phone, "done", default);
        _sent.Clear();
        _buttons.Clear();
        return engine;
    }

    private void AiReturns(AiMessageAnalysis analysis) =>
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(analysis);

    private static AiMessageAnalysis Order(string name, string product, int qty, string? phone = "03001234567") => new()
    {
        Intent = "new_order",
        IsOrderAttempt = true,
        Order = new AiOrderDraft { CustomerName = name, Phone = phone, Items = { new AiOrderItemDraft { ProductName = product, MatchedCatalogProductName = product, Quantity = qty } } }
    };

    [Fact]
    public async Task SavedOrder_OffersReceiptAndShippedAsTaps_UndoIsTyped_WhoseLabelsAreRealCommands()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);
        _buttons.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        var id = (await db.Orders.AsNoTracking().SingleAsync()).Id;
        var labels = Assert.Single(_buttons, b => b.Buttons.Contains($"Receipt {id}")).Buttons;
        Assert.Equal(new[] { $"Receipt {id}", $"Mark #{id} shipped", $"Cancel #{id}" }, labels);
        Assert.All(labels, l => Assert.True(l.Length <= 20));
        Assert.Equal(CommandKind.Receipt, CommandParser.TryParse(labels[0])?.Kind);
        Assert.Equal(CommandKind.MarkStatus, CommandParser.TryParse(labels[1])?.Kind);
        Assert.Equal(CommandKind.Undo, CommandParser.TryParse("undo")?.Kind);
    }

    [Fact]
    public async Task Onboarding_SavesOptionalDetails_AndStartsFreeTrial()
    {
        using var db = _dbFactory.CreateContext();
        var engine = IndustryEngine(db);
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        Assert.Contains(_sent, m => m.Contains("dukaan kis qisam ki hai"));

        // The kind of shop is the last step: setup is complete. Instagram is not asked.
        await engine.HandleIncomingMessageAsync(Phone, "clothing", default);
        await engine.HandleIncomingMessageAsync(Phone, "Sirf dukaan par", default);

        var seller = await db.Sellers.FirstAsync();
        Assert.Equal("Lahore", seller.City);
        Assert.Equal("Kapray / Lawn / Boutique", seller.BusinessType);
        Assert.NotNull(seller.TrialEndsAt);
        Assert.Contains(_sent, m => m.Contains("14 din ka FREE trial"));
    }

    [Fact]
    public async Task ExpiredTrial_PausesAccess_ThenPlanAndPaidReactivate()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db, new BillingOptions { PaymentNumber = "0300-0000000" });
        var seller = await db.Sellers.FirstAsync();
        seller.TrialEndsAt = DateTime.UtcNow.AddDays(-1);
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "orders today", default);
        Assert.Contains(_sent, m => m.Contains("free trial khatam ho gaya"));
        Assert.DoesNotContain(_sent, m => m.Contains("Today's Orders") || m.Contains("Aaj koi order"));

        await engine.HandleIncomingMessageAsync(Phone, "Basic - Rs.300", default);
        Assert.Contains(_sent, m => m.Contains("Basic plan select ho gaya") && m.Contains("0300-0000000"));

        await engine.HandleIncomingMessageAsync(Phone, "paid", default);
        seller = await db.Sellers.FirstAsync();
        Assert.Equal(SubscriptionPlan.Basic, seller.Plan);
        Assert.True(seller.SubscriptionActiveUntil > DateTime.UtcNow.AddDays(27));
        _founderAlerts.Verify(f => f.NotifyAsync(seller.Id, It.Is<string>(s => s.Contains("PAID")), It.IsAny<CancellationToken>()), Times.Once);

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "loyal customers", default);
        Assert.Contains(_sent, m => m.Contains("Pro plan"));
    }

    [Fact]
    public async Task ExpiredTrial_ResetAccountConfirmation_IsNotSwallowedByBilling()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db, new BillingOptions { PaymentNumber = "0300-0000000" }, "Shirt - 1800");
        var seller = await db.Sellers.FirstAsync();
        seller.TrialEndsAt = DateTime.UtcNow.AddDays(-1);
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "reset account", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        seller = await db.Sellers.FirstAsync();
        Assert.False(seller.OnboardingComplete);
        Assert.Equal(0, await db.Products.CountAsync());
        Assert.Null(seller.City);
        Assert.Null(seller.BusinessType);
        Assert.Null(seller.InstagramHandle);
        Assert.Contains(_sent, m => m.Contains("Account reset ho gaya"));
    }

    [Fact]
    public async Task Onboarding_SellerDescribingOwnStock_IsNotTreatedAsAnOrder()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db);
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha.collections" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        // Even if the model wrongly calls this an order, there is no buyer phone, so it must not end setup or start the trial.
        AiReturns(Order("Mere", "lawn suit", 4, phone: null));

        await engine.HandleIncomingMessageAsync(Phone, "mere paas 4 lawn ke suit hain, 3500 rupay", default);

        var seller = await db.Sellers.FirstAsync();
        Assert.False(seller.OnboardingComplete);
        Assert.Equal(0, await db.Orders.CountAsync());
        Assert.DoesNotContain(_sent, m => m.Contains("Yeh to order lag raha hai"));
    }

    [Fact]
    public async Task WeightProducts_QuickAdd_AndOrderShowsPackTotal()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "Sugar 5 kg - 500", default);
        Assert.Contains(_sent, m => m.Contains("Sugar (5 kg) catalog mein add ho gaya!\n• Price: Rs.500"));
        var sugar = await db.Products.FirstAsync(p => p.Name == "Sugar");
        Assert.Equal("kg", sugar.UnitType);
        Assert.Equal(5m, sugar.UnitQty);

        AiReturns(Order("Bilal", "Sugar - 5kg", 2, "03001112222"));
        await engine.HandleIncomingMessageAsync(Phone, "Bilal, 2 sugar, 03001112222", default);
        Assert.Contains(_sent, m => m.Contains("Sugar (5kg pack) × 2 = 10kg") && m.Contains("Rs.1,000"));
    }

    [Fact]
    public async Task PriceTiers_PickTheRightRateForTheQuantity()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "Dakao Kaju - price tiers: 1kg=320, 10kg=300, 25kg=280", default);
        Assert.Contains(_sent, m => m.Contains("1-9 kg: Rs.320/kg") && m.Contains("10-24 kg: Rs.300/kg") && m.Contains("25+ kg: Rs.280/kg"));

        AiReturns(Order("Ahmed", "Dakao Kaju", 15));
        await engine.HandleIncomingMessageAsync(Phone, "Ahmed, 15kg dakao kaju, 03001234567", default);
        Assert.Contains(_sent, m => m.Contains("Rs.300/kg (10kg+ tier)") && m.Contains("Total: Rs.4,500"));

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(4500m, (await db.Orders.FirstAsync()).Total);
    }

    [Fact]
    public async Task DeliveryCharge_DefaultIsAdded_CanBeChangedWhileConfirming_AndOnASavedOrder()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "delivery 200", default);
        Assert.Equal(200m, (await db.Sellers.FirstAsync()).DefaultDeliveryCharge);
        Assert.Contains(_sent, m => m.Contains("Delivery charge Rs.200 set"));

        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);
        Assert.Contains(_sent, m => m.Contains("Delivery: Rs.200") && m.Contains("Total: Rs.2,000"));

        // While confirming, "delivery 300" changes only this order and keeps the draft open.
        await engine.HandleIncomingMessageAsync(Phone, "delivery 300", default);
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await db.Sessions.FirstAsync()).State);
        Assert.Contains(_sent, m => m.Contains("Delivery: Rs.300") && m.Contains("Total: Rs.2,100"));
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        var order = await db.Orders.FirstAsync();
        Assert.Equal(300m, order.DeliveryCharge);
        Assert.Equal(2100m, order.Total);
        Assert.Equal(200m, (await db.Sellers.FirstAsync()).DefaultDeliveryCharge);

        await engine.HandleIncomingMessageAsync(Phone, $"order {order.Id} free delivery", default);
        await db.Entry(order).ReloadAsync();
        Assert.Equal(0m, order.DeliveryCharge);
        Assert.Equal(1800m, order.Total);
    }

    [Fact]
    public async Task DeliveryCharge_WrittenInTheOrderText_IsUsed_WithoutTypingItAgain()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleIncomingMessageAsync(Phone, "delivery 200", default);
        AiReturns(Order("Sara", "Shirt", 1)); // the model didn't pick it up

        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567, delivery 350", default);

        Assert.Contains(_sent, m => m.Contains("Delivery: Rs.350") && m.Contains("Total: Rs.2,150"));
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        var order = await db.Orders.FirstAsync();
        Assert.Equal(350m, order.DeliveryCharge);
        Assert.Equal(200m, (await db.Sellers.FirstAsync()).DefaultDeliveryCharge);
    }

    [Fact]
    public async Task DeliveryCharge_FromTheModel_IsUsed_AndTheSellersTextWins()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var fromModel = Order("Sara", "Shirt", 1);
        fromModel.Order!.DeliveryCharge = 150;
        AiReturns(fromModel);
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567 (screenshot jaisa)", default);
        Assert.Contains(_sent, m => m.Contains("Delivery: Rs.150"));
        await engine.HandleIncomingMessageAsync(Phone, "cancel", default);

        var overridden = Order("Sara", "Shirt", 1);
        overridden.Order!.DeliveryCharge = 150;
        AiReturns(overridden);
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567, free delivery", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(0m, (await db.Orders.FirstAsync()).DeliveryCharge);
    }

    [Fact]
    public async Task DeliveryCharge_IsNotDiscounted()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        db.Discounts.Add(new OrderTrackerBot.Domain.Entities.Discount { SellerId = (await db.Sellers.FirstAsync()).Id, Code = "HALF", Type = DiscountType.Percent, Value = 50 });
        await db.SaveChangesAsync();
        await engine.HandleIncomingMessageAsync(Phone, "delivery 250", default);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "new_order", IsOrderAttempt = true,
            Order = new AiOrderDraft { CustomerName = "Sara", Phone = "03001234567", DiscountCode = "HALF",
                Items = { new AiOrderItemDraft { ProductName = "Shirt", MatchedCatalogProductName = "Shirt", Quantity = 1 } } }
        });

        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567, code HALF", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        var order = await db.Orders.FirstAsync();
        Assert.Equal(900m, order.DiscountAmount);   // 50% of 1800, delivery excluded
        Assert.Equal(1150m, order.Total);           // 900 + 250
    }

    [Fact]
    public async Task Returned_OnlyForShippedOrDelivered_AndDroppedFromSales()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        var order = await db.Orders.FirstAsync();

        await engine.HandleIncomingMessageAsync(Phone, $"mark {order.Id} returned", default);
        Assert.Contains(_sent, m => m.Contains("bheja hi nahi gaya") && m.Contains($"cancel order {order.Id}"));
        await db.Entry(order).ReloadAsync();
        Assert.Equal(OrderStatus.Pending, order.Status);

        await engine.HandleIncomingMessageAsync(Phone, $"mark {order.Id} shipped", default);
        await engine.HandleIncomingMessageAsync(Phone, "Sara ka order wapas aa gaya", default);
        await db.Entry(order).ReloadAsync();
        Assert.Equal(OrderStatus.Returned, order.Status);
        Assert.NotNull(order.ReturnedAt);
        Assert.Contains(_sent, m => m.Contains("RETURNED") && m.Contains("Sales reports se"));

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "today's summary", default);
        Assert.Contains(_sent, m => m.Contains("Orders: 0") && m.Contains("Returned: 1") && m.Contains("Rs.0"));

        await engine.HandleIncomingMessageAsync(Phone, "undo", default);
        await db.Entry(order).ReloadAsync();
        Assert.Equal(OrderStatus.Shipped, order.Status);
    }

    private async Task<OrderTrackerBot.Domain.Entities.Order> SaveSaraFrockOrderAsync(ConversationEngine engine, AppDbContext db, string? text = null, AiMessageAnalysis? analysis = null)
    {
        AiReturns(analysis ?? Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, text ?? "Sara, 1 shirt, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        return await db.Orders.Include(o => o.Items).Include(o => o.Customer).OrderBy(o => o.Id).LastAsync();
    }

    [Fact]
    public async Task OrderLookup_ShowsTheOrderDateInSellerTime()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var order = await SaveSaraFrockOrderAsync(engine, db);
        var local = OrderTrackerBot.Application.Time.SellerClock.ToLocal(null, order.CreatedAt);

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "Sara ka order", default);

        Assert.Contains(_sent, m => m.Contains("Ordered: ") && m.Contains(local.ToString("dd MMM yyyy")));
    }

    [Fact]
    public async Task EditOrder_ChangesItemsCustomerAndDelivery_ThenDone_ThenUndoRestoresEverything()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var order = await SaveSaraFrockOrderAsync(engine, db);
        Assert.Contains(_sent, m => m.Contains($"edit order {order.Id}"));

        await engine.HandleIncomingMessageAsync(Phone, $"edit order {order.Id}", default);
        Assert.Equal(ConversationState.AwaitingOrderEdit, (await db.Sessions.FirstAsync()).State);
        Assert.Contains(_sent, m => m.Contains("1. Shirt x1") && m.Contains("remove 2"));

        await engine.HandleIncomingMessageAsync(Phone, "1 = 3", default);
        await engine.HandleIncomingMessageAsync(Phone, "add Lawn Suit 1", default);
        Assert.Contains(_sent, m => m.Contains("Lawn Suit x1 add") && m.Contains("Total: Rs.8,900"));
        await engine.HandleIncomingMessageAsync(Phone, "remove 1", default);
        await engine.HandleIncomingMessageAsync(Phone, "phone 0300-9998888", default);
        await engine.HandleIncomingMessageAsync(Phone, "address House 5, Gulberg", default);
        await engine.HandleIncomingMessageAsync(Phone, "delivery 200", default);
        await engine.HandleIncomingMessageAsync(Phone, "done", default);

        Assert.Equal(ConversationState.Idle, (await db.Sessions.FirstAsync()).State);
        Assert.Contains(_sent, m => m.Contains($"Order #{order.Id} save ho gaya"));
        await db.Entry(order).ReloadAsync();
        await db.Entry(order.Customer!).ReloadAsync();
        var items = await db.OrderItems.Where(i => i.OrderId == order.Id).ToListAsync();
        Assert.Equal("Lawn Suit", Assert.Single(items).ProductNameSnapshot);
        Assert.Equal(3500m, order.Subtotal);
        Assert.Equal(200m, order.DeliveryCharge);
        Assert.Equal(3700m, order.Total);
        Assert.Equal("03009998888", order.Customer!.Phone);
        Assert.Equal("House 5, Gulberg", order.Customer.Address);

        // One undo puts the whole edit session back.
        await engine.HandleIncomingMessageAsync(Phone, "undo", default);
        await db.Entry(order).ReloadAsync();
        await db.Entry(order.Customer).ReloadAsync();
        items = await db.OrderItems.Where(i => i.OrderId == order.Id).ToListAsync();
        Assert.Equal("Shirt", Assert.Single(items).ProductNameSnapshot);
        Assert.Equal(1, items[0].Quantity);
        Assert.Equal(1800m, order.Total);
        Assert.Equal(0m, order.DeliveryCharge);
        Assert.Equal("03001234567", order.Customer.Phone);
        Assert.Null(order.Customer.Address);
    }

    [Fact]
    public async Task EditOrder_RecalculatesAPercentDiscount_AndWarnsWhenAlreadyPaid()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        db.Discounts.Add(new OrderTrackerBot.Domain.Entities.Discount { SellerId = (await db.Sellers.FirstAsync()).Id, Code = "HALF", Type = DiscountType.Percent, Value = 50 });
        await db.SaveChangesAsync();
        var order = await SaveSaraFrockOrderAsync(engine, db, "Sara, 1 shirt, 03001234567, code HALF", new AiMessageAnalysis
        {
            Intent = "new_order", IsOrderAttempt = true,
            Order = new AiOrderDraft { CustomerName = "Sara", Phone = "03001234567", DiscountCode = "HALF",
                Items = { new AiOrderItemDraft { ProductName = "Shirt", MatchedCatalogProductName = "Shirt", Quantity = 1 } } }
        });
        await engine.HandleIncomingMessageAsync(Phone, $"mark {order.Id} paid", default);

        await engine.HandleIncomingMessageAsync(Phone, $"order {order.Id} edit", default);
        await engine.HandleIncomingMessageAsync(Phone, "1 = 2", default);

        await db.Entry(order).ReloadAsync();
        Assert.Equal(3600m, order.Subtotal);
        Assert.Equal(1800m, order.DiscountAmount);
        Assert.Equal(1800m, order.Total);
        Assert.Contains(_sent, m => m.Contains("Payment PAID thi") && m.Contains("farq"));
    }

    [Fact]
    public async Task EditOrder_GuardsAndExits()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var order = await SaveSaraFrockOrderAsync(engine, db);

        await engine.HandleIncomingMessageAsync(Phone, "edit order", default);            // latest order
        await engine.HandleIncomingMessageAsync(Phone, "remove 1", default);              // last item can't go
        Assert.Contains(_sent, m => m.Contains("aakhri item") && m.Contains($"cancel order {order.Id}"));
        await engine.HandleIncomingMessageAsync(Phone, "add Shalwar 1", default);
        Assert.Contains(_sent, m => m.Contains("\"Shalwar\" catalog mein nahi mila"));
        await engine.HandleIncomingMessageAsync(Phone, "kuch bhi", default);
        Assert.Contains(_sent, m => m.Contains("samajh nahi aaya", StringComparison.OrdinalIgnoreCase) && m.Contains("done"));

        await engine.HandleIncomingMessageAsync(Phone, "orders today", default);           // a real command leaves edit mode
        Assert.Equal(ConversationState.Idle, (await db.Sessions.FirstAsync()).State);

        await engine.HandleIncomingMessageAsync(Phone, $"cancel order {order.Id}", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        await engine.HandleIncomingMessageAsync(Phone, $"edit order {order.Id}", default);
        Assert.Contains(_sent, m => m.Contains("CANCELLED hai") && m.Contains("badla nahi"));
        Assert.Equal(ConversationState.Idle, (await db.Sessions.FirstAsync()).State);
    }

    [Fact]
    public async Task Advance_InOrderText_ThenPartPayments_UntilPaid_AndUndo()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567, advance 500 jazzcash", default);
        Assert.Contains(_sent, m => m.Contains("Paid: Rs.500 | Baqi: Rs.1,300"));
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        var order = await db.Orders.FirstAsync();
        Assert.Equal(500m, order.AmountPaid);
        Assert.Equal(PaymentStatus.Unpaid, order.PaymentStatus);

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "unpaid orders", default);
        Assert.Contains(_sent, m => m.Contains("baqi Rs.1,300") && m.Contains("Total pending: Rs.1,300"));

        await engine.HandleIncomingMessageAsync(Phone, $"order {order.Id}", default);
        Assert.Contains(_sent, m => m.Contains($"📦 Order #{order.Id}") && m.Contains("PARTLY PAID — Rs.500 mila, baqi Rs.1,300") && m.Contains($"edit order {order.Id}"));

        await engine.HandleIncomingMessageAsync(Phone, $"order {order.Id} advance 800", default);
        Assert.Contains(_sent, m => m.Contains("Ab tak Rs.1,300 / Rs.1,800 — baqi Rs.500"));
        await engine.HandleIncomingMessageAsync(Phone, $"order {order.Id} paid 500", default);
        await db.Entry(order).ReloadAsync();
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
        Assert.Equal(1800m, order.AmountPaid);

        await engine.HandleIncomingMessageAsync(Phone, "undo", default);
        await db.Entry(order).ReloadAsync();
        Assert.Equal(PaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Equal(1300m, order.AmountPaid);

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "today's summary", default);
        // The order is COD (the model found no payment method) with part paid up front: received money counts, not just fully-paid orders.
        Assert.Contains(_sent, m => m.Contains("COD se wasool raqam: Rs.1,300"));
    }

    [Fact]
    public async Task Advance_OverTotal_ShowsChangeDue_AndStoresTotalAsPaid()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Ali", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Ali, 1 shirt, advance 5000", default);

        Assert.Contains(_sent, m => m.Contains("Paid: Rs.1,800 | Baqi: Rs.0") && m.Contains("Wapsi / Extra Advance: Rs.3,200"));
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        var order = await db.Orders.FirstAsync();
        Assert.Equal(1800m, order.Total);
        Assert.Equal(1800m, order.AmountPaid);
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
    }

    [Fact]
    public async Task Advance_TypedWhileConfirming_IsApplied_AndFullAdvanceMeansPaid()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);

        await engine.HandleIncomingMessageAsync(Phone, "advance 1800", default);
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await db.Sessions.FirstAsync()).State);
        Assert.Contains(_sent, m => m.Contains("Paid: Rs.1,800 | Baqi: Rs.0"));
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        var order = await db.Orders.FirstAsync();
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
        Assert.Equal(1800m, order.AmountPaid);
    }

    [Fact]
    public async Task MarkPaid_And_CodCollected_RecordTheFullAmount()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567, advance 300", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        var order = await db.Orders.FirstAsync();

        await engine.HandleIncomingMessageAsync(Phone, $"mark {order.Id} delivered", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default); // cash collected?
        Assert.Contains(_sent, m => m.Contains("Rs.1,500 COD collected"));
        await db.Entry(order).ReloadAsync();
        Assert.Equal(1800m, order.AmountPaid);
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
    }

    private async Task<int?> StockOf(AppDbContext db, string name) =>
        (await db.Products.AsNoTracking().FirstAsync(p => p.Name == name)).StockQty;

    [Fact]
    public async Task Stock_FollowsTheOrderLifecycle_AndWarnsWhenLow()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleIncomingMessageAsync(Phone, "stock Shirt 5", default);
        Assert.Contains(_sent, m => m.Contains("Shirt — stock: 5"));

        // Save: 2 shirts held -> 3 left: low for the stock list, but an order warns only at 2 or fewer.
        AiReturns(Order("Sara", "Shirt", 2));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 2 shirt, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(3, await StockOf(db, "Shirt"));
        Assert.DoesNotContain(_sent, m => m.Contains("Stock alert"));
        Assert.Null(await StockOf(db, "Lawn Suit")); // untracked stays untracked
        var order = await db.Orders.FirstAsync();

        // Edit 2 -> 4: two more held; undo gives them back.
        await engine.HandleIncomingMessageAsync(Phone, $"edit order {order.Id}", default);
        await engine.HandleIncomingMessageAsync(Phone, "1 = 4", default);
        await engine.HandleIncomingMessageAsync(Phone, "done", default);
        Assert.Equal(1, await StockOf(db, "Shirt"));
        Assert.Contains(_sent, m => m.Contains("Stock alert") && m.Contains("Shirt: sirf 1 bache"));
        await engine.HandleIncomingMessageAsync(Phone, "undo", default);
        Assert.Equal(3, await StockOf(db, "Shirt"));

        // Shipped then returned: the goods come back. Undo of the return holds them again.
        await engine.HandleIncomingMessageAsync(Phone, $"mark {order.Id} shipped", default);
        Assert.Equal(3, await StockOf(db, "Shirt"));
        await engine.HandleIncomingMessageAsync(Phone, $"mark {order.Id} returned", default);
        Assert.Equal(5, await StockOf(db, "Shirt"));
        await engine.HandleIncomingMessageAsync(Phone, "undo", default);
        Assert.Equal(3, await StockOf(db, "Shirt"));

        // Cancel releases the stock.
        await engine.HandleIncomingMessageAsync(Phone, $"cancel order {order.Id}", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(5, await StockOf(db, "Shirt"));

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "stock", default);
        Assert.Contains(_sent, m => m.Contains("Stock (1)") && m.Contains("Shirt: 5"));
        await engine.HandleIncomingMessageAsync(Phone, "catalog", default);
        Assert.Contains(_sent, m => m.Contains("Shirt - Rs.1,800 (stock 5)"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    [InlineData(1000)]
    public async Task OrderWithAZeroNegativeOrHugeQuantity_IsNotDrafted(int qty)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", qty));
        await engine.HandleIncomingMessageAsync(Phone, "Sara shirt 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Contains(_sent, m => m.Contains($"quantity {qty} sahi nahi"));
        Assert.Equal(0, await db.Orders.CountAsync());
    }

    [Theory]
    [InlineData("-500")]
    [InlineData("0")]
    [InlineData("99999999999")]
    public async Task PriceForAnUnknownProduct_MustBeARealAmount(string reply)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Stole", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara 1 stole 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "1", default);
        await engine.HandleIncomingMessageAsync(Phone, reply, default);
        Assert.DoesNotContain(await db.Products.AsNoTracking().ToListAsync(), p => p.Name == "Stole");
    }

    [Fact]
    public async Task OrderQuantityInAnotherUnit_IsAskedAbout_NotSavedAsPieces()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 2));
        await engine.HandleIncomingMessageAsync(Phone, "Sara 2 kg Shirt 03001234567", default);
        Assert.Contains(_sent, m => m.Contains("kg") && m.Contains("piece"));
        Assert.Equal(0, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task OrderInKilos_ForAFiveKiloPackListing_IsAskedAbout()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db, null, "Chini 5 kg - 950", "Shirt - 1800");
        AiReturns(Order("Sara", "Chini", 2));
        await engine.HandleIncomingMessageAsync(Phone, "Sara 2 kg chini 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        // 2 kg must not become two 5 kg packs (Rs.1,900) without a question.
        Assert.Contains(_sent, m => m.Contains("5 kg pack"));
        Assert.Equal(0, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task Stock_AddAndOff_AndOverselling_IsBlocked()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleIncomingMessageAsync(Phone, "stock Shirt 1", default);
        await engine.HandleIncomingMessageAsync(Phone, "stock Shirt +1", default);
        Assert.Equal(2, await StockOf(db, "Shirt"));

        // 3 ordered, 2 in stock: the YES saves nothing and says what is short.
        var ordersBefore = await db.Orders.CountAsync();
        AiReturns(Order("Sara", "Shirt", 3));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 3 shirt, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(2, await StockOf(db, "Shirt"));
        Assert.Equal(ordersBefore, await db.Orders.CountAsync());
        Assert.Contains(_sent, m => m.Contains("stock kam hai", StringComparison.OrdinalIgnoreCase) && m.Contains("stock 2, order 3"));
        // The draft is kept (F8): the seller edits it or saves anyway. Here it is dropped on purpose.
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, db.Sessions.AsNoTracking().Single().State);
        await engine.HandleIncomingMessageAsync(Phone, "cancel", default);

        // Exactly the stock left: saved, and the last piece is flagged.
        AiReturns(Order("Sara", "Shirt", 2));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 2 shirt, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(0, await StockOf(db, "Shirt"));
        Assert.Equal(ordersBefore + 1, await db.Orders.CountAsync());
        Assert.Contains(_sent, m => m.Contains("Shirt: stock khatam (0)"));

        await engine.HandleIncomingMessageAsync(Phone, "stock shirt off", default);
        Assert.Null(await StockOf(db, "Shirt"));
        await engine.HandleIncomingMessageAsync(Phone, "stock Shalwar 5", default);
        Assert.Contains(_sent, m => m.Contains("\"Shalwar\" catalog mein nahi mila"));
    }

    [Fact]
    public async Task VoiceNote_IsTranscribed_Echoed_AndHandledLikeText()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("voice-1", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync("delivery 200");
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, transcriber: transcriber.Object);

        await engine.HandleAudioMessageAsync(Phone, "voice-1");

        Assert.Contains(_sent, m => m == "🎤 Maine suna:\n\u2068delivery 200\u2069");
        Assert.Contains(_sent, m => m.Contains("Delivery charge Rs.200 set"));
        Assert.Equal(200m, (await db.Sellers.FirstAsync()).DefaultDeliveryCharge);
    }

    [Fact]
    public async Task VoiceNote_WhenTranscriptionFails_AsksToResend_AndReports()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("voice-2", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        var issues = new Mock<IIssueReporter>();
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object,
            issues: issues.Object, transcriber: transcriber.Object);

        await engine.HandleAudioMessageAsync(Phone, "voice-2");

        Assert.Contains(_sent, m => m.Contains("Voice message samajh nahi aaya"));
        issues.Verify(i => i.ReportAsync(IssueCodes.VoiceTranscriptionFailed, Phone, It.IsAny<string?>(), null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task VoiceNote_WithoutTranscription_KeepsTheSendTextReply()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleAudioMessageAsync(Phone, "voice-3");

        Assert.Contains(_sent, m => m.Contains("Voice message mila") && m.Contains("TEXT"));
    }

    // The live note at 11:05: "مجھے نا کل جو ہے آرسرز وہ دکھائیے". The speech model read it as a request for help, and every step was dropped
    // as "not clear". A note that names orders asks today or yesterday instead.
    [Fact]
    public async Task VoiceNote_NamingOrders_WhenEveryStepIsDropped_AsksTodayOrYesterday()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("voice-4", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("مجھے نا کل جو ہے آرسرز وہ دکھائیے");
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, transcriber: transcriber.Object);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "kya karun" }, Actions = { "reply" }, Spans = { "آج کے آرسرز" } });

        await engine.HandleAudioMessageAsync(Phone, "voice-4");

        Assert.DoesNotContain(_sent, m => m.Contains("saaf nahi thi"));
        Assert.Contains(_sent, m => m.Contains("Aap ke orders dekhne hain"));
    }

    // The live note: the seller asked for today's orders, the rewrite said "orders yesterday". A note that asks to see orders asks the day instead.
    [Fact]
    public async Task VoiceNote_AskingForOrders_WithYesterdayRewrite_AsksTheDayInsteadOfRunningIt()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("voice-5", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("مجھے آج کے آرڈرز وہ دکھائیے");
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, transcriber: transcriber.Object);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "orders yesterday" }, Actions = { "command" }, Spans = { "مجھے آج کے آرڈرز وہ دکھائیے" } });

        await engine.HandleAudioMessageAsync(Phone, "voice-5");

        Assert.Contains(_sent, m => m.Contains("Aap ke orders dekhne hain"));
        Assert.DoesNotContain(_sent, m => m.Contains("Yesterday") || m.Contains("kal ke orders dikhaye"));
    }

    // The live note: the bot asked "Kaun sa client?" with buttons, and a tap on one was then read as a new message. The buttons must be a question the bot waits on.
    [Fact]
    public async Task VoiceClarificationButtons_AreAWaitingQuestion_SoATapIsReadAsAChoice()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("voice-6", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("کون سا کلائنٹ ہو گیا میں نے تو کچھ کیا ہی نہیں");
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, transcriber: transcriber.Object);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Question = "Kaun sa client?", Options = { "امتیاز", "نئے کلائنٹ" } });

        await engine.HandleAudioMessageAsync(Phone, "voice-6");

        var session = await db.Sessions.FirstAsync();
        Assert.Equal(ConversationState.AwaitingClarificationChoice, session.State);

        await engine.HandleIncomingMessageAsync(Phone, "1", default);

        Assert.DoesNotContain(_sent, m => m.Contains("Aap kya kehna chahte hain"));
    }

    private async Task<ConversationEngine> VoiceEngineAtAddProductAsync(AppDbContext db, string transcript)
    {
        var setup = Engine(db);
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha.collections" })
            await setup.HandleIncomingMessageAsync(Phone, m, default);
        _sent.Clear();
        _media.Setup(m => m.DownloadAsync("voice-ctx", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(transcript);
        return new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, transcriber: transcriber.Object);
    }

    [Theory]
    [InlineData(10, "bohot chhota ya khaali")]
    [InlineData(ConversationEngine.MaxVoiceBytes + 1, "bohot lamba")]
    public async Task VoiceNote_EmptyOrOversized_IsNotTranscribed(int size, string reply)
    {
        using var db = _dbFactory.CreateContext();
        var voice = await VoiceEngineAtAddProductAsync(db, "Lawn Suit - 3500");
        _media.Setup(m => m.DownloadAsync("voice-size", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[size], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        voice = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, transcriber: transcriber.Object);

        await voice.HandleAudioMessageAsync(Phone, "voice-size", "wamid.size");

        Assert.Contains(_sent, m => m.Contains(reply));
        _sender.Verify(x => x.SendButtonsMessageAsync(Phone, It.Is<string>(b => b.Contains(reply)), It.Is<IReadOnlyList<string>>(b => b.Contains("Main Menu")), It.IsAny<CancellationToken>()), Times.Once);
        transcriber.Verify(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("expense", "expense")]
    [InlineData("yeh kharcha hai", "expense")]
    [InlineData("mark as wages", "wages")]
    [InlineData("تنخواہ", "wages")]
    [InlineData("this is a customer", "customer")]
    [InlineData("order", "order")]
    [InlineData("other", "other")]
    [InlineData("Add product", "products")]
    [InlineData("add products", "products")]
    public void PictureLabel_IsReadFromAShortReply(string message, string kind)
    {
        Assert.True(PictureLabels.TryParseReply(message, out var found));
        Assert.Equal(kind, found);
    }

    [Theory]
    [InlineData("expense 500 petrol")]      // a real command, not a label
    [InlineData("orders today")]
    [InlineData("haan")]
    [InlineData("")]
    public void PictureLabel_IsNotAnythingElse(string message)
    {
        Assert.False(PictureLabels.TryParseReply(message, out _));
    }

    [Fact]
    public void PictureStep_IsBuiltOnlyFromWhatWasRead_AndParsesAsTheRightCommand()
    {
        Assert.Equal("expense 800 petrol", ConversationEngine.BuildPictureStep("expense", new AiPictureReading { Amount = 800, Note = "petrol" }, ""));
        Assert.Equal("wages Ali 5000", ConversationEngine.BuildPictureStep("wages", new AiPictureReading { Name = "Ali", Amount = 5000 }, ""));
        Assert.Equal("customer add Sara, Model Town Lahore, 03001234567",
            ConversationEngine.BuildPictureStep("customer", new AiPictureReading { Name = "Sara", Address = "Model Town", City = "Lahore", Phone = "0300-1234567" }, ""));
        Assert.Null(ConversationEngine.BuildPictureStep("expense", new AiPictureReading { Note = "petrol" }, ""));   // no amount: never guessed
        Assert.Null(ConversationEngine.BuildPictureStep("wages", new AiPictureReading { Amount = 5000 }, ""));        // no name
        Assert.Null(ConversationEngine.BuildPictureStep("expense", null, ""));
    }

    [Fact]
    public void PictureStep_Menu_KeepsPricesAndSectionCategories()
    {
        var reading = new AiPictureReading
        {
            Products =
            {
                new AiPictureProduct { Name = "Aloo Paratha", Price = 70, Category = "Paratha" },
                new AiPictureProduct { Name = "Doodh Patti", Price = 120, Category = "Chai" },
                new AiPictureProduct { Name = "Chicken Biryani", Price = 250 },
            }
        };
        var step = ConversationEngine.BuildPictureStep("products", reading, "");
        Assert.Equal("Aloo Paratha - 70, category Paratha\nDoodh Patti - 120, category Chai\nChicken Biryani - 250", step);
        Assert.Equal(CommandKind.AddProductsBulk, CommandParser.TryParse(step!)?.Kind);
    }

    [Fact]
    public async Task Picture_WithAnExpenseCaption_IsReadAsAnExpense_AndSavedAfterYes()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("pic-1", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.ReadPictureAsync("expense", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading { Amount = 800, Note = "petrol" });
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);
        _sent.Clear();

        await withMedia.HandleImageMessageAsync(Phone, "pic-1", "expense");

        Assert.Contains(_sent, m => m.Contains("expense 800 petrol") && m.Contains("YES"));
        Assert.Equal(0, await db.Expenses.CountAsync());                 // nothing saved before YES
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(1, await db.Expenses.CountAsync());
    }

    [Fact]
    public async Task Picture_WithoutACaption_IsLabelledByTheNextMessage()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("pic-2", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _ai.Setup(a => a.ReadPictureAsync("wages", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading { Name = "Ali", Amount = 5000 });
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);

        await withMedia.HandleImageMessageAsync(Phone, "pic-2", null);
        _sent.Clear();
        await withMedia.HandleIncomingMessageAsync(Phone, "yeh wages hai", default);

        Assert.Contains(_sent, m => m.Contains("wages Ali 5000") && m.Contains("YES"));
    }

    [Fact]
    public async Task SeveralPictures_OneLabel_ReadsAllOfThem_UnderOneYes()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        foreach (var id in new[] { "p1", "p2", "p3", "p4", "p5", "p6" })
            _media.Setup(m => m.DownloadAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        var amount = 100;
        _ai.Setup(a => a.ReadPictureAsync("expense", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new AiPictureReading { Amount = amount += 100, Note = "bill" });
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);

        foreach (var id in new[] { "p1", "p2", "p3", "p4", "p5", "p6" })
            await withMedia.HandleImageMessageAsync(Phone, id, null);
        _sent.Clear();
        await withMedia.HandleIncomingMessageAsync(Phone, "expense", default);

        // only the newest five are remembered, each read once, and one YES covers them all
        _ai.Verify(a => a.ReadPictureAsync("expense", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Exactly(ConversationEngine.MaxPendingPictures));
        Assert.Contains(_sent, m => m.Contains("expense 200 bill") && m.Contains("expense 600 bill") && m.Contains("YES"));
        await withMedia.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(ConversationEngine.MaxPendingPictures, await db.Expenses.CountAsync());
    }

    [Fact]
    public async Task APictureTheBotAnswered_IsNotReadAgainByALaterTypeWord()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("p1", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        // the picture is answered as a payment receipt, so nothing asks "what is this?"
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Receipt = new AiPaymentReceipt { Amount = 500 } });
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);

        await withMedia.HandleImageMessageAsync(Phone, "p1", null);
        await withMedia.HandleIncomingMessageAsync(Phone, "products", default);

        _ai.Verify(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void GuideTaps_AreCommandsTheParserKnows()
    {
        foreach (var (label, value) in ConversationEngine.GuideChoices)
        {
            Assert.NotNull(CommandParser.TryParse(value));
            Assert.True(label.Length <= 24, label);                // a list row title
        }
    }

    [Fact]
    public async Task TwoNotUnderstoodMessagesInARow_GetTheThreeButtonGuide_OnceUnderstoodResetsTheCount()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis { Intent = "unclear" });
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "qwzx plmk", default);
        Assert.DoesNotContain(_sent, m => m.Contains("Aap ki baat theek se samajh nahi aayi"));

        await engine.HandleIncomingMessageAsync(Phone, "vbnm asdf", default);
        Assert.Contains(_sent, m => m.Contains("Aap ki baat theek se samajh nahi aayi"));
        Assert.Single(_sent, m => m.Contains("Aap ki baat theek se samajh nahi aayi"));

        // an understood message in between starts the count again
        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "orders today", default);
        await engine.HandleIncomingMessageAsync(Phone, "poiu lkjh", default);
        Assert.DoesNotContain(_sent, m => m.Contains("Aap ki baat theek se samajh nahi aayi"));
    }

    [Fact]
    public async Task LongNote_OneDoubtfulTask_DoesNotThrowAwayTheOthers()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var voice = VoiceEngine(db, "expense 300 petrol likh do aur expense 500 packaging likh do");
        // the model got the second amount wrong (900 for the 500 that was said)
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation
            {
                Steps = { "expense 300 petrol", "expense 900 packaging" },
                Actions = { "command", "command" },
                Spans = { "expense 300 petrol likh do", "expense 500 packaging likh do" }
            });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.long");

        var expenses = await db.Expenses.ToListAsync();
        Assert.Single(expenses);                                       // the good task ran
        Assert.Equal(300, expenses[0].Amount);
        Assert.Contains(_sent, m => m.Contains("expense 900 packaging"));   // the doubtful one is listed as not done
    }

    [Theory]
    [InlineData("shayad expense 300 petrol likh do aur expense 500 packaging likh do", "expense 300 petrol likh do", "expense 500 packaging likh do")]   // hedge in the note
    [InlineData("expense 300 petrol likh do aur expense 500 packaging likh do", "expense 300 petrol hai", "expense 500 packaging likh do")]                 // span not in the note: not the seller's words
    public async Task LongNote_PartialFallback_IsClosed_WhenTheSpansCannotBeTrusted(string transcript, string span1, string span2)
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var voice = VoiceEngine(db, transcript);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation
            {
                Steps = { "expense 300 petrol", "expense 900 packaging" },
                Actions = { "command", "command" },
                Spans = { span1, span2 }
            });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.closed");

        Assert.Equal(0, await db.Expenses.CountAsync());   // nothing ran: the whole note was asked again
    }

    [Fact]
    public void PictureTypeTaps_AreWordsThePictureLabelParserKnows()
    {
        foreach (var (label, value) in ConversationEngine.PictureTypeChoices)
        {
            Assert.True(PictureLabels.TryParseReply(value, out _), value);
            Assert.True(label.Length <= 24, label);
        }
    }

    [Fact]
    public async Task UnlabelledPicture_ThatIsNotAnOrderOrReceipt_AsksWhatItIs_AndATapLabelsIt()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("pic-ask", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _ai.Setup(a => a.ReadPictureAsync("expense", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading { Amount = 450, Note = "chai" });
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);
        _sent.Clear();

        await withMedia.HandleImageMessageAsync(Phone, "pic-ask", null);
        Assert.Contains(_sent, m => m.Contains("Yeh tasveer kis kaam ki hai"));
        _sent.Clear();

        await withMedia.HandleIncomingMessageAsync(Phone, "expense", default);   // the tap sends the type word
        Assert.Contains(_sent, m => m.Contains("expense 450 chai") && m.Contains("YES"));
    }

    [Fact]
    public async Task PriceListPicture_BecomesProductLines_AndIsSavedAfterYes()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("pic-list", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading
            {
                Products =
                {
                    new AiPictureProduct { Name = "Raw Silk Suit", Price = 3500, Cost = 2400 },
                    new AiPictureProduct { Name = "Pashmina Shawl", Price = 800 },
                    new AiPictureProduct { Name = "Unclear item", Price = null },   // no readable price: left out
                }
            });
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);
        var before = await db.Products.CountAsync();
        _sent.Clear();

        await withMedia.HandleImageMessageAsync(Phone, "pic-list", "products");

        Assert.Contains(_sent, m => m.Contains("Raw Silk Suit - 3500, cost 2400") && m.Contains("Pashmina Shawl - 800") && !m.Contains("Unclear") && m.Contains("YES"));
        Assert.Equal(before, await db.Products.CountAsync());           // nothing is saved before YES
        await withMedia.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(before + 2, await db.Products.CountAsync());
    }

    [Fact]
    public async Task UnlabelledPriceList_IsRecognised_MarksDoubtfulAndExistingRows_AndNeedsYes()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        db.Products.Add(new Product { SellerId = (await db.Sellers.FirstAsync()).Id, Name = "Doodh Patti", Price = 100 });
        await db.SaveChangesAsync();
        _media.Setup(m => m.DownloadAsync("pic-menu", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _ai.Setup(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading
            {
                Products =
                {
                    new AiPictureProduct { Name = "Green Tea", Price = 120, Category = "Chai", Confidence = 0.96 },
                    new AiPictureProduct { Name = "Black Tea", Price = 100, Category = "Chai", Confidence = 0.6 },
                    new AiPictureProduct { Name = "Doodh Patti", Price = 120, Category = "Chai", Confidence = 0.9 },
                }
            });
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);
        var before = await db.Products.CountAsync();
        _sent.Clear();

        await withMedia.HandleImageMessageAsync(Phone, "pic-menu", null);

        Assert.Contains(_sent, m => m.Contains("Green Tea - 120, category Chai") && !m.Contains("❓ Green Tea")
            && m.Contains("❓ Black Tea - 100, category Chai") && m.Contains("Doodh Patti - 120, category Chai (update)") && m.Contains("YES"));
        Assert.DoesNotContain(_sent, m => m.Contains("Yeh tasveer kis kaam ki hai"));   // no type question: it was recognised
        Assert.Equal(before, await db.Products.CountAsync());                             // nothing saved before YES

        // YES runs the ordinary bulk handler: two new products, and the existing one is repriced.
        await withMedia.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(before + 2, await db.Products.CountAsync());
        Assert.Equal(120, (await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Doodh Patti")).Price);
    }

    [Fact]
    public async Task UnlabelledPriceList_No_SavesNothing()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("pic-no", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _ai.Setup(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading { Products = { new AiPictureProduct { Name = "Tea", Price = 100 }, new AiPictureProduct { Name = "Rice", Price = 200 }, new AiPictureProduct { Name = "Daal", Price = 300 } } });
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);
        var before = await db.Products.CountAsync();

        await withMedia.HandleImageMessageAsync(Phone, "pic-no", null);
        await withMedia.HandleIncomingMessageAsync(Phone, "no", default);

        Assert.Equal(before, await db.Products.CountAsync());
    }

    [Fact]
    public async Task UnlabelledPicture_WithFewerThanThreePricedRows_StillAsksWhatItIs()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("pic-two", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _ai.Setup(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading { Products = { new AiPictureProduct { Name = "Tea", Price = 100 }, new AiPictureProduct { Name = "Rice", Price = 200 } } });
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);
        _sent.Clear();

        await withMedia.HandleImageMessageAsync(Phone, "pic-two", null);

        Assert.Contains(_sent, m => m.Contains("Yeh tasveer kis kaam ki hai"));
    }

    [Fact]
    public void DoubtfulPictureLines_AreOnlyLowConfidenceProductRows()
    {
        var reading = new AiPictureReading
        {
            Products =
            {
                new AiPictureProduct { Name = "A Tea", Price = 100, Confidence = 0.5 },
                new AiPictureProduct { Name = "B Tea", Price = 100, Confidence = 0.9 },
                new AiPictureProduct { Name = "C Tea", Price = 100 },   // no confidence given: not flagged
            }
        };
        Assert.Equal(new[] { "A Tea - 100" }, ConversationEngine.DoubtfulPictureLines("products", reading));
        Assert.Empty(ConversationEngine.DoubtfulPictureLines("expense", reading));
    }

    [Fact]
    public void VoiceStats_CountOutcomesByNameOnly()
    {
        VoiceStats.Clear();
        VoiceStats.Record("decision_execute");
        VoiceStats.Record("decision_execute");
        VoiceStats.Record("refused_too_long");

        Assert.Equal(new[] { ("decision_execute", 2), ("refused_too_long", 1) }, VoiceStats.Snapshot());
    }

    [Theory]
    [InlineData("expense 800 petrol", "✅ Rs.800 likho")]
    [InlineData("wages Ali 5000", "✅ Rs.5000 dein")]
    [InlineData("cancel order 12", "✅ Order #12 cancel")]
    [InlineData("customer add Sara, Model Town", "✅ Customer save")]
    [InlineData("customer Ayesha price 71000", "✅ Rs.71000 karo")]           // any other single step with one amount
    [InlineData("expense 123456789012 rent", "✅ Haan, karo")]               // the fact does not fit a 20-character button
    public void YesButton_NamesTheFactWorthReading(string step, string label)
    {
        var yes = ConversationEngine.YesButtonLabel(new[] { step });

        Assert.Equal(label, yes);
        Assert.True(yes.Length <= 20);
    }

    [Fact]
    public void YesButton_CountsTheEntriesWhenThereAreSeveral()
    {
        Assert.Equal("✅ 3 kaam karo", ConversationEngine.YesButtonLabel(new[] { "expense 100 a", "expense 200 b", "expense 300 c" }));
        Assert.Equal("✅ 2 products", ConversationEngine.YesButtonLabel(new[] { "Suit - 3500\nShawl - 800" }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmButtons_TapYesSavesAndTapNoDoesNot(bool tapYes)
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("pic-tap", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.ReadPictureAsync("expense", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading { Amount = 800, Note = "petrol" });
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);
        _buttons.Clear();

        await withMedia.HandleImageMessageAsync(Phone, "pic-tap", "expense");

        var asked = Assert.Single(_buttons, b => b.Body.Contains("expense 800 petrol"));
        Assert.Equal(new[] { "✅ Rs.800 likho", "❌ Nahi" }, asked.Buttons);
        await withMedia.HandleIncomingMessageAsync(Phone, tapYes ? "✅ Rs.800 likho" : "❌ Nahi", default);
        Assert.Equal(tapYes ? 1 : 0, await db.Expenses.CountAsync());
    }

    [Fact]
    public async Task PictureExpense_AfterSixteenYeses_IsSavedWithoutAsking_AndUndoBringsTheQuestionBack()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("pic-trust", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.ReadPictureAsync("expense", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading { Amount = 800, Note = "petrol" });
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object,
            features: new FeatureOptions { StrategyLearning = true, ShortcutButtons = false, ConfirmButtons = false, SuggestionButtons = false, SetupNudges = false, IndustryQuestion = false });

        for (var i = 0; i < 16; i++)
        {
            await engine.HandleImageMessageAsync(Phone, "pic-trust", "expense");
            await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        }
        Assert.Equal(16, await db.Expenses.CountAsync());

        _sent.Clear();
        await engine.HandleImageMessageAsync(Phone, "pic-trust", "expense");             // 17th: no question
        Assert.Equal(17, await db.Expenses.CountAsync());
        Assert.Contains(_sent, m => m.Contains("undo"));
        Assert.DoesNotContain(_sent, m => m.Contains("YES"));

        await engine.HandleIncomingMessageAsync(Phone, "undo", default);                  // a correction
        Assert.Equal(16, await db.Expenses.CountAsync());
        _sent.Clear();
        await engine.HandleImageMessageAsync(Phone, "pic-trust", "expense");
        Assert.Equal(16, await db.Expenses.CountAsync());                                 // asked again, nothing saved yet
        Assert.Contains(_sent, m => m.Contains("YES"));
    }

    [Fact]
    public async Task FirstUnlabelledPicture_GetsTheClearPhotoTip_OnlyOnce_AndALabelledOneNever()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("pic-tip", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _ai.Setup(a => a.ReadPictureAsync("expense", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading { Amount = 100, Note = "x" });
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);

        _sent.Clear();
        await withMedia.HandleImageMessageAsync(Phone, "pic-tip", "expense");          // labelled: the seller already knows
        Assert.DoesNotContain(_sent, m => m.Contains("Saaf tasveer ke liye"));

        await withMedia.HandleIncomingMessageAsync(Phone, "no", default);
        _sent.Clear();
        await withMedia.HandleImageMessageAsync(Phone, "pic-tip", null);               // first without a label
        Assert.Contains(_sent, m => m.Contains("Saaf tasveer ke liye") && m.Contains("caption"));

        _sent.Clear();
        await withMedia.HandleImageMessageAsync(Phone, "pic-tip", null);               // not again
        Assert.DoesNotContain(_sent, m => m.Contains("Saaf tasveer ke liye"));
    }

    [Fact]
    public async Task LimitsCommand_ExplainsWhatTheBotAccepts_AndRozanaListsTheDailyJobs()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "limits", default);
        Assert.Contains(_sent, m => m.Contains("Voice note: 90 second tak") && m.Contains("Tasveerein"));

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "rozana", default);
        Assert.Contains(_sent, m => m.Contains("Roz ke kaam"));
    }

    [Fact]
    public async Task Picture_LabelledOther_SavesNothing()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("pic-3", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        var withMedia = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);
        _sent.Clear();

        await withMedia.HandleImageMessageAsync(Phone, "pic-3", "other");

        Assert.Contains(_sent, m => m.Contains("kuch save nahi kiya"));
        _ai.Verify(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, "ikhatar hazar")]    // second model reads every amount word: its text is the note
    [InlineData(false, "ekhatarr hazar")]  // second model has the same problem: the first text stays
    public async Task VoiceNote_UnreadableAmountWord_GetsASecondOpinion(bool secondReadsCleanly, string expectedEcho)
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("voice-two", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync("ekhatarr hazar");
        transcriber.Setup(t => t.TranscribeSecondOpinionAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(secondReadsCleanly ? "ikhatar hazar" : "ekhatarr hazar");
        var voice = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, transcriber: transcriber.Object);
        AiReturns(new AiMessageAnalysis { Intent = "unclear" });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-two", "wamid.two");

        Assert.Contains(_sent, m => m.Contains($"Maine suna:\n\u2068{expectedEcho}\u2069"));
        transcriber.Verify(t => t.TranscribeSecondOpinionAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task VoiceNote_IsRewrittenInContext_ThenHandledByTheNormalEngine()
    {
        using var db = _dbFactory.CreateContext();
        const string spoken = "mere paas 4 lawn ke suit hain, 3500 rupay";
        var engine = await VoiceEngineAtAddProductAsync(db, spoken);
        AiVoiceContext? seen = null;
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), spoken, It.IsAny<CancellationToken>()))
            .Callback<AiVoiceContext, string, CancellationToken>((c, _, _) => seen = c)
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "Lawn Suit - 3500" } });

        await engine.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Contains("Waiting for products to add", seen!.Situation);
        Assert.Contains(_sent, m => m.Contains($"Maine suna:\n\u2068{spoken}\u2069") && m.Contains("Samjha: \"Lawn Suit - 3500\""));
        Assert.True(await db.Products.AnyAsync(p => p.Name == "Lawn Suit"));
        Assert.False((await db.Sellers.FirstAsync()).OnboardingComplete);
    }

    private void AiSaysNewProducts() =>
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Khaddar Chadar" }, new AiNewProduct { Name = "Wool Stole", Price = 800 } }
        });

    [Fact]
    public async Task SellerNamingProducts_IsNotAnOrder_SavesPricedOnes_AndAsksForTheRestsPrice()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiSaysNewProducts();

        await engine.HandleIncomingMessageAsync(Phone, "teen chadar khaddar ki aur do wool ke stole 800 ke naye products hain", default);

        Assert.True(await db.Products.AnyAsync(p => p.Name == "Wool Stole" && p.Price == 800));
        Assert.False(await db.Products.AnyAsync(p => p.Name == "Khaddar Chadar"));
        Assert.Contains(_sent, m => m.Contains("Wool Stole") && m.Contains("add ho gaye") && m.Contains("naya product: Khaddar Chadar"));
        Assert.Equal(0, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task Onboarding_NamingProductsWithoutPrices_AsksForPrices_AndStaysInSetup()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db);
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha.collections" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        AiSaysNewProducts();

        await engine.HandleIncomingMessageAsync(Phone, "teen chadar khaddar ki aur do wool ke stole naye products hain", default);

        Assert.False((await db.Sellers.FirstAsync()).OnboardingComplete);
        Assert.Contains(_sent, m => m.Contains("Khaddar Chadar") && m.Contains("price"));
        Assert.Equal(0, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task OnePriceForAllPendingProducts_PricesThem_InsteadOfCreatingAnotherProduct()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Khaddar" }, new AiNewProduct { Name = "Karandi" }, new AiNewProduct { Name = "Boski" } }
        });
        await engine.HandleIncomingMessageAsync(Phone, "teen naye products hain khaddar karandi boski", default);

        AiAnalysisContext? seen = null;
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiAnalysisContext, string, CancellationToken>((c, _, _) => seen = c)
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "add_products",
                NewProducts =
                {
                    new AiNewProduct { Name = "Khaddar", Price = 5000 }, new AiNewProduct { Name = "Karandi", Price = 5000 }, new AiNewProduct { Name = "Boski", Price = 5000 }
                }
            });
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "Teenon ki price 5000 fi suit ke hisaab se hai", default);

        Assert.Equal(new[] { "Khaddar", "Karandi", "Boski" }, seen!.PendingPriceProducts);
        Assert.Equal(3, await db.Products.CountAsync(p => new[] { "Khaddar", "Karandi", "Boski" }.Contains(p.Name) && p.Price == 5000));
        Assert.False(await db.Products.AnyAsync(p => p.Name == "suit"));
        Assert.DoesNotContain(_sent, m => m.Contains("order nahi"));

        // Nothing is waiting any more, so the next analysis gets no pending names.
        await engine.HandleIncomingMessageAsync(Phone, "kuch aur", default);
        Assert.Empty(seen!.PendingPriceProducts);
    }

    [Fact]
    public async Task NewProduct_PriceTheSellerNeverWrote_IsDropped_AndAskedFor()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Cotton Suit", Price = 3500 } } // copied from the catalog's "Lawn Suit - 3500"
        });

        await engine.HandleIncomingMessageAsync(Phone, "teen cotton suit naye products hain", default);

        Assert.False(await db.Products.AnyAsync(p => p.Name == "Cotton Suit"));
        Assert.Contains(_sent, m => m.Contains("Cotton Suit") && m.Contains("Iski sale price likhein"));
    }

    [Fact]
    public async Task VoiceNote_StepsWithAnActionThatIsNotValidNow_AreDropped()
    {
        using var db = _dbFactory.CreateContext();
        const string spoken = "suit 5000";
        var engine = await VoiceEngineAtAddProductAsync(db, spoken);
        AiVoiceContext? seen = null;
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), spoken, It.IsAny<CancellationToken>()))
            .Callback<AiVoiceContext, string, CancellationToken>((c, _, _) => seen = c)
            .ReturnsAsync(new AiVoiceInterpretation
            {
                Steps = { "Suit - 5000", "setup", "yes", "done" },
                Actions = { "reply", "command", "yes", "done" }
            });

        await engine.HandleAudioMessageAsync(Phone, "voice-ctx");

        // While adding products only reply / done / skip / help are valid: the invented "setup" and "yes" never run, and "done" needs the seller to say it.
        Assert.Equal(new[] { "reply", "done", "skip", "help" }, seen!.AllowedActions);
        Assert.True(await db.Products.AnyAsync(p => p.Name == "Suit" && p.Price == 5000));
        Assert.False((await db.Sellers.AsNoTracking().FirstAsync()).OnboardingComplete);
        Assert.DoesNotContain(_sent, m => m.Contains("Kya update karna hai"));
    }

    [Fact]
    public async Task VoiceNote_WhenNoStepIsValidNow_FallsBackToTheTranscript()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var voice = VoiceEngine(db, "haan kar do");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "yes" }, Actions = { "yes" } }); // nothing is waiting for a yes
        AiReturns(new AiMessageAnalysis { Intent = "unclear" });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        // The invented "yes" is not run: the plain transcript went through the normal engine instead (it was not understood there either).
        Assert.DoesNotContain(_sent, m => m.Contains("Samjha"));
        Assert.Contains(_sent, m => m.Contains("Maine suna:\n\u2068haan kar do\u2069"));
    }

    [Fact]
    public async Task VoiceNote_EditSequence_KeepsEditStepsAndDone_AfterEditOrder()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var order = await SaveSaraFrockOrderAsync(engine, db);
        var voice = VoiceEngine(db, "sara ke shirt ki price pandrah sau lagao");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation
            {
                Steps = { $"edit order {order.Id}", "price 1 = 1500", "done" },
                Actions = { "command", "edit_step", "done" }
            });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Contains(_sent, m => m.Contains($"edit order {order.Id}") && m.Contains("price 1 = 1500") && m.Contains("done"));
        Assert.Equal(ConversationState.AwaitingVoiceConfirmation, (await db.Sessions.FirstAsync()).State);
    }

    [Fact]
    public async Task SpokenProductWithCostAndStock_IsRemembered_UntilThePriceArrives()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts =
            {
                new AiNewProduct { Name = "Polo Shirt", Cost = 300, Stock = 10, Attributes = { ["fabric"] = "cotton" } },
                new AiNewProduct { Name = "Jeans", Cost = 9999 } // 9999 was never said: dropped
            }
        });

        await engine.HandleIncomingMessageAsync(Phone, "mere paas 10 cotton polo shirt hain jo 300 mein aati hain aur jeans", default);

        Assert.False(await db.Products.AnyAsync(p => p.Name == "Polo Shirt"));
        Assert.Contains(_sent, m => m.Contains("Polo Shirt (cost Rs.300, stock 10, fabric: cotton)") && !m.Contains("9999"));

        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Polo Shirt", Price = 500 }, new AiNewProduct { Name = "Jeans", Price = 500 } }
        });
        await engine.HandleIncomingMessageAsync(Phone, "dono ki price 500 hai", default);

        var polo = await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Polo Shirt");
        Assert.Equal((500m, 300m, 10), (polo.Price, polo.CostPrice!.Value, polo.StockQty!.Value));
        Assert.Contains("cotton", polo.AttributesJson);
        Assert.Null((await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Jeans")).CostPrice);
    }

    [Fact]
    public async Task ProductWithCostStockAndAttributes_SavesAllOfThem_AndEchoesWhatWasSaved()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "Polo Shirt - 500, cost 300, stock 10, color white, fabric: cotton", default);

        var product = await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Polo Shirt");
        Assert.Equal(500, product.Price);
        Assert.Equal(300, product.CostPrice);
        Assert.Equal(10, product.StockQty);
        Assert.Equal("white", product.Color);
        Assert.Contains("cotton", product.AttributesJson);
        Assert.Contains(_sent, m => m.Contains("cost Rs.300") && m.Contains("• Stock: 10") && m.Contains("fabric: cotton"));

        // Sending it again only changes what was written.
        await engine.HandleIncomingMessageAsync(Phone, "Polo Shirt - 520, cost 310", default);
        product = await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Polo Shirt");
        Assert.Equal(520, product.Price);
        Assert.Equal(310, product.CostPrice);
        Assert.Equal(10, product.StockQty);
        Assert.Equal("white", product.Color);
    }

    [Theory]
    [InlineData("Polo Shirt - 500, cost 300", true)]
    [InlineData("Polo Shirt - 500, cost price 300, qty 10", true)]
    [InlineData("Polo Shirt - 500, delivery 250", false)]
    [InlineData("Ayesha - 500, lahore", false)]
    [InlineData("Polo Shirt - 500, cost lots", false)]
    public void ProductLine_DetailsAreOnlyAcceptedWhenEveryPartIsKnown(string line, bool isProduct) =>
        Assert.Equal(isProduct, CommandParser.TryParseProductLine(line, out ProductLine? _));

    [Theory]
    [InlineData("supplier", "vendor")]
    [InlineData("Wholesaler", "vendor")]
    [InlineData("maker", "manufacturer")]
    [InlineData("Company", "manufacturer")]
    [InlineData("dept", "department")]
    [InlineData("qism", "category")]
    [InlineData(" fabric ", "fabric")]
    public void CanonicalDetailName_FoldsSynonyms_AndLeavesOtherNamesAlone(string written, string expected) =>
        Assert.Equal(expected, CommandParser.CanonicalDetailName(written));

    [Fact]
    public void ProductLine_SynonymsLandOnOneStoredName_AndCategoryHasItsOwnField()
    {
        Assert.True(CommandParser.TryParseProductLine("Polo Shirt - 500, supplier: Ali Traders, maker: Lucky, dept: Men, fabric: cotton, qism: Shirts", out ProductLine? line));
        var extras = line!.Extras!;
        Assert.Equal("Shirts", extras.Category);
        Assert.Equal("Ali Traders", extras.Attributes!["vendor"]);
        Assert.Equal("Lucky", extras.Attributes["manufacturer"]);
        Assert.Equal("Men", extras.Attributes["department"]);
        Assert.Equal("cotton", extras.Attributes["fabric"]);
        Assert.False(extras.Attributes.ContainsKey("supplier"));
    }

    [Theory]
    [InlineData("products vendor Ali Traders", "vendor", "Ali Traders")]
    [InlineData("products by category Shirts", "category", "Shirts")]
    [InlineData("catalog supplier: Ali", "vendor", "Ali")]
    [InlineData("products department Men", "department", "Men")]
    [InlineData("products vendor", "vendor", null)]
    [InlineData("products categories", "category", null)]
    public void CatalogFilter_ParsesFieldAndValue(string text, string field, string? value)
    {
        var cmd = CommandParser.TryParse(text);
        Assert.Equal(CommandKind.CatalogFilter, cmd?.Kind);
        Assert.Equal((field, value), (cmd!.Text, cmd.Text2));
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("products")]
    [InlineData("Shirt - 1800")]
    public void CatalogFilter_DoesNotHijackPlainCatalogOrProductLines(string text) =>
        Assert.NotEqual(CommandKind.CatalogFilter, CommandParser.TryParse(text)?.Kind);

    [Fact]
    public async Task ProductsWithVendorAndCategory_AreSavedUnderOneName_AndCanBeFiltered()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        // A category must exist before a product line may use it: the seller creates it first.
        var sellerId = (await db.Sellers.SingleAsync()).Id;
        db.Categories.AddRange(
            new OrderTrackerBot.Domain.Entities.Category { SellerId = sellerId, Name = "Shirts" },
            new OrderTrackerBot.Domain.Entities.Category { SellerId = sellerId, Name = "Suits" });
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "Polo Shirt - 500, category: Shirts, supplier: Ali Traders, department: Men", default);
        await engine.HandleIncomingMessageAsync(Phone, "Check Shirt - 700, category: Shirts, vendor: ali traders", default);
        await engine.HandleIncomingMessageAsync(Phone, "Lawn Suit - 3500, category: Suits, vendor: Noor Textiles", default);

        var polo = await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Polo Shirt");
        Assert.Equal("Shirts", polo.Category);
        Assert.Contains("\"vendor\"", polo.AttributesJson);
        Assert.DoesNotContain("supplier", polo.AttributesJson);

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "products vendor Ali Traders", default);
        Assert.Contains(_sent, m => m.Contains("Polo Shirt") && m.Contains("Check Shirt") && !m.Contains("Lawn Suit") && m.Contains("2 products"));

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "products category Suits", default);
        Assert.Contains(_sent, m => m.Contains("Lawn Suit") && !m.Contains("Polo Shirt"));

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "products vendor", default);
        Assert.Contains(_sent, m => m.Contains("Ali Traders (2)") && m.Contains("Noor Textiles (1)"));

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "products vendor Nobody", default);
        Assert.Contains(_sent, m => m.Contains("\"Nobody\" vendor wala koi product nahi mila") && m.Contains("Noor Textiles"));

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "products manufacturer", default);
        Assert.Contains(_sent, m => m.Contains("Manufacturer abhi kisi product par likha hua nahi"));
    }

    [Fact]
    public async Task SpokenProductCategory_GoesToTheCategoryField()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Polo Shirt", Price = 500, Attributes = { ["category"] = "Shirts", ["supplier"] = "Ali Traders" } } }
        });

        await engine.HandleIncomingMessageAsync(Phone, "mere paas polo shirt hai 500 ki, shirts category, supplier Ali Traders", default);

        var polo = await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Polo Shirt");
        Assert.Equal("Shirts", polo.Category);
        Assert.Contains("\"vendor\"", polo.AttributesJson);
    }

    [Theory]
    [InlineData("naya product hoodie hai, paintees piece hain, cost paanch sau, price barah sau")]
    [InlineData("نیا پروڈکٹ ہڈی ہے، پینتیس پیس ہیں، کوسٹ پانچ سو، پرائس بارہ سو")]
    public async Task NewProduct_NumbersSaidInWords_AreKept_LikeNumbersWrittenInDigits(string spoken)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Hoodie", Price = 1200, Cost = 500, Stock = 35 } }
        });

        await engine.HandleIncomingMessageAsync(Phone, spoken, default);

        // With confirmation on the draft is shown first; either way the three numbers must reach the reply or the saved product.
        var saved = await db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Name == "Hoodie");
        if (saved is not null) Assert.Equal((1200m, 500m, 35), (saved.Price, saved.CostPrice!.Value, saved.StockQty!.Value));
        else Assert.Contains(_sent, m => m.Contains("Hoodie") && m.Contains("1,200") && m.Contains("500") && m.Contains("35"));
        Assert.DoesNotContain(_sent, m => m.Contains("sale price bata dein") && m.Contains("Hoodie"));
    }

    [Fact]
    public async Task NewProduct_WithSeveralColoursAndSizes_BecomesOneListingPerCombination_WithoutSpreadingTheStock()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Hoodie", Price = 1200, Cost = 500, Stock = 35, Colors = { "red", "blue" }, Sizes = { "small", "large" } } }
        });

        await engine.HandleIncomingMessageAsync(Phone, "mere paas naya product hai hoodie 1200 ka, cost 500, 35 piece, red blue, small large", default);

        var listings = await db.Products.AsNoTracking().Where(p => p.Name == "Hoodie").ToListAsync();
        Assert.Equal(new[] { "blue/large", "blue/small", "red/large", "red/small" }, listings.Select(p => $"{p.Color}/{p.Size}").OrderBy(x => x).ToArray());
        Assert.All(listings, p => Assert.Equal((1200m, 500m), (p.Price, p.CostPrice!.Value)));
        // The 35 belonged to one of the four; the bot cannot tell which, so none of them gets it.
        Assert.All(listings, p => Assert.Null(p.StockQty));
    }

    [Fact]
    public async Task NewProduct_PriceRange_AsksForOnePrice_AndKeepsTheVariantsUntilItArrives()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Jacket", PriceLow = 1200, PriceHigh = 1700, Colors = { "red", "blue" } } }
        });

        await engine.HandleIncomingMessageAsync(Phone, "mere paas naya product hai jacket, 1200 se 1700 tak, red blue", default);

        Assert.False(await db.Products.AnyAsync(p => p.Name == "Jacket"));
        Assert.Contains(_sent, m => m.Contains("Jacket") && m.Contains("Rs.1,200") && m.Contains("Rs.1,700") && m.Contains("ek price"));

        // The seller picks one price: both colours are created with it.
        await engine.HandleIncomingMessageAsync(Phone, "1200", default);
        var listings = await db.Products.AsNoTracking().Where(p => p.Name == "Jacket").ToListAsync();
        Assert.Equal(new[] { "blue", "red" }, listings.Select(p => p.Color!).OrderBy(x => x).ToArray());
        Assert.All(listings, p => Assert.Equal(1200m, p.Price));
    }

    [Fact]
    public async Task NewProduct_ColourOrSizeThatWasNotSaid_IsNotMadeUp()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Scarf", Price = 400, Colors = { "green", "black" }, Sizes = { "xl", "xxl" } } }
        });

        await engine.HandleIncomingMessageAsync(Phone, "mere paas naya product hai scarf 400 ka", default);

        var listings = await db.Products.AsNoTracking().Where(p => p.Name == "Scarf").ToListAsync();
        Assert.Single(listings);
        Assert.Null(listings[0].Color);
        Assert.Null(listings[0].Size);
    }

    [Fact]
    public async Task NewProduct_CostOrStockTheSellerNeverSaid_IsNotSaved_AndTheSellerIsToldInsteadOfSilence()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Muffler", Price = 300, Cost = 777, Stock = 9999 } }
        });

        await engine.HandleIncomingMessageAsync(Phone, "mere paas naya product hai muffler 300 ka", default);

        var muffler = await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Muffler");
        Assert.Null(muffler.CostPrice);
        Assert.Null(muffler.StockQty);
        Assert.Contains(_sent, m => m.Contains("Muffler ki cost") && !m.Contains("777"));
        Assert.Contains(_sent, m => m.Contains("Muffler ki stock") && !m.Contains("9999"));
    }

    [Fact]
    public async Task NewProduct_NumberInAnUnlistedSpelling_IsBelieved_WhenTheModelQuotesWordsThatAreInTheMessage()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Coat", Price = 900, PriceWords = "nau sooo", Cost = 500, CostWords = "panch sarpe" } }
        });

        await engine.HandleIncomingMessageAsync(Phone, "mere paas naya product hai coat nau sooo ka, cost panch sarpe", default);

        var coat = await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Coat");
        Assert.Equal((900m, 500m), (coat.Price, coat.CostPrice!.Value));
    }

    [Theory]
    [InlineData("mere paas naya product hai coat ka", "nau sau")]            // the quoted words were never said
    [InlineData("mere paas naya product hai coat 500 ka", "500 ka")]         // the quoted words name another amount than 900
    [InlineData("mere paas naya product hai coat ka", null)]                 // no words to show
    public async Task NewProduct_NumberWithNoRealWordsBehindIt_IsNotBelieved_AndThePriceIsAskedFor(string said, string? words)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "add_products",
            NewProducts = { new AiNewProduct { Name = "Coat", Price = 900, PriceWords = words } }
        });

        await engine.HandleIncomingMessageAsync(Phone, said, default);

        Assert.False(await db.Products.AnyAsync(p => p.Name == "Coat"));
        Assert.Contains(_sent, m => m.Contains("Coat") && m.Contains("Iski sale price likhein"));
    }

    [Fact]
    public async Task VoiceAnswer_ToANumberedProductQuestion_IsTheListNumber_EvenWhenNoDigitWasSpoken()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis
        {
            Intent = "new_order",
            IsOrderAttempt = true,
            Order = new AiOrderDraft { CustomerName = "Ali", Phone = "03001234567", Items = { new AiOrderItemDraft { ProductName = "Shampoo", Quantity = 1 } } }
        });
        await engine.HandleIncomingMessageAsync(Phone, "Ali ka order shampoo 1 03001234567", default);
        Assert.Contains(_sent, m => m.Contains("catalog mein nahi mila"));
        _sent.Clear();

        _media.Setup(m => m.DownloadAsync("voice-pick", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("jee haan yeh naya product hai to yeh add kar lein catalog mein");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "1" }, Actions = { "choose" } });
        var voice = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, transcriber: transcriber.Object);

        await voice.HandleAudioMessageAsync(Phone, "voice-pick", "wamid.pick");

        Assert.DoesNotContain(_sent, m => m.Contains("kuch nahi chalaya"));
        Assert.Contains(_sent, m => m.Contains("Shampoo") && m.Contains("price"));
    }

    [Theory]
    [InlineData("price dedh sau rupay", 150)]
    [InlineData("پرائزز ڈیڑھ سو روپے۔", 150)]
    [InlineData("teen hazar paanch sau", 3500)]
    public async Task VoiceNote_WithOneAmount_AnswersTheWaitingNewProductsPrice_WithoutNeedingTheRewrite(string spoken, int price)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "add_products", NewProducts = { new AiNewProduct { Name = "Shampoo" } } });
        await engine.HandleIncomingMessageAsync(Phone, "mere paas naya product hai shampoo", default);
        Assert.Contains(_sent, m => m.Contains("Iski sale price likhein"));

        _media.Setup(m => m.DownloadAsync("voice-price", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(spoken);
        // The rewrite would have been useless here; the price must not depend on it.
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation());
        var voice = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, transcriber: transcriber.Object);

        await voice.HandleAudioMessageAsync(Phone, "voice-price", "wamid.price");

        Assert.Equal(price, (await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Shampoo")).Price);
    }

    private async Task<ConversationEngine> DraftWaitingForYesAsync(AppDbContext db, bool dynamicAnswers)
    {
        await OnboardAsync(db);
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, features: new FeatureOptions { DynamicAnswers = dynamicAnswers });
        AiReturns(Order("Ali", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Ali ka order shirt 1 03001234567", default);
        Assert.Equal(0, await db.Orders.CountAsync());   // a draft is waiting for the answer
        return engine;
    }

    [Fact]
    public async Task ATrailingColour_ThatTheSellerAlreadyUsed_IsSplitOff_WithoutAnyColourListedInCode()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleIncomingMessageAsync(Phone, "Eye laal - 300", default);              // "laal" is not known yet: it stays in the name
        await engine.HandleIncomingMessageAsync(Phone, "Lipstick - 900, color laal", default);  // the seller names a colour on a product
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "Foundation laal - 1200", default);      // now "laal" is this seller's colour
        await engine.HandleIncomingMessageAsync(Phone, "Eye laal - 350", default);              // a listing with this exact name already exists

        var foundation = await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Foundation");
        Assert.Equal(("laal", 1200m), (foundation.Color, foundation.Price));
        Assert.False(await db.Products.AnyAsync(p => p.Name == "Foundation laal"));
        var eye = await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Eye laal");
        Assert.Equal(350m, eye.Price);
        Assert.Null(eye.Color);
        Assert.False(await db.Products.AnyAsync(p => p.Name == "Eye"));
    }

    [Fact]
    public async Task ATrailingWord_ThatIsNotAColourThisSellerUsed_StaysInTheName()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleIncomingMessageAsync(Phone, "Lipstick - 900, color laal", default);

        await engine.HandleIncomingMessageAsync(Phone, "Foundation neela - 1200", default);

        Assert.True(await db.Products.AnyAsync(p => p.Name == "Foundation neela" && p.Color == null));
    }

    private async Task<ConversationEngine> AtTheShopTypeQuestionAsync(AppDbContext db, bool dynamicAnswers)
    {
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, null, _media.Object,
            features: new FeatureOptions { ShortcutButtons = false, IndustryQuestion = true, DynamicAnswers = dynamicAnswers });
        // The kind of shop is asked after the shop name and the city (which can be skipped).
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "skip" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        Assert.Contains(_sent, m => m.Contains("dukaan kis qisam ki hai"));
        _sent.Clear();
        AiReturns(new AiMessageAnalysis { Intent = "unclear" });
        return engine;
    }

    [Theory]
    [InlineData("qalam")]
    [InlineData("qalam dawaat aur kaghaz bechta hoon")]
    public async Task ShopTypeInWords_MatchingNoAlias_IsReadByTheAi_WhenItQuotesWordsThatAreInTheMessage(string said)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await AtTheShopTypeQuestionAsync(db, dynamicAnswers: true);
        _ai.Setup(a => a.ReadChoiceWithQuoteAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiChoiceReading { Option = 2, Quote = "qalam" });

        await engine.HandleIncomingMessageAsync(Phone, said, default);

        var seller = await db.Sellers.AsNoTracking().FirstAsync();
        Assert.True(seller.OnboardingComplete);
        Assert.Equal(IndustryProfiles.All.Append(IndustryProfiles.General).ElementAt(1).Title, seller.BusinessType);
    }

    [Theory]
    [InlineData(2, "ghadi")]     // the quoted words are not in the message
    [InlineData(0, "qalam")]     // the AI says none of them
    [InlineData(9, "qalam")]     // not an option of the list
    public async Task ShopTypeInWords_IsNotChosen_WithoutRealProof(int option, string quote)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await AtTheShopTypeQuestionAsync(db, dynamicAnswers: true);
        _ai.Setup(a => a.ReadChoiceWithQuoteAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiChoiceReading { Option = option, Quote = quote });

        await engine.HandleIncomingMessageAsync(Phone, "qalam dawaat aur kaghaz bechta hoon", default);

        // Not chosen: setup is not finished and the list is shown again.
        Assert.False((await db.Sellers.AsNoTracking().FirstAsync()).OnboardingComplete);
        Assert.NotEmpty(_sent);
    }

    [Fact]
    public async Task ShopTypeInWords_DoesNotCallTheAi_WhenTheFlagIsOff()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await AtTheShopTypeQuestionAsync(db, dynamicAnswers: false);

        await engine.HandleIncomingMessageAsync(Phone, "qalam dawaat aur kaghaz bechta hoon", default);

        _ai.Verify(a => a.ReadChoiceWithQuoteAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.False((await db.Sellers.AsNoTracking().FirstAsync()).OnboardingComplete);
    }

    [Theory]
    [InlineData(true, false)]    // flag on, the AI says it fits: the report runs
    [InlineData(true, true)]     // flag on, the AI says it does not fit: the sentence goes to the order reader
    [InlineData(false, true)]    // flag off: the rule is never second-guessed
    public async Task AReportRuleMatch_OnASentence_IsCheckedByTheAi_OnlyWhenTheFlagIsOn(bool flag, bool aiSaysNoFit)
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, features: new FeatureOptions { RuleSecondOpinionReports = flag });
        AiReturns(new AiMessageAnalysis { Intent = "unclear" });
        _ai.Setup(a => a.ConfirmCommandMatchAsync(It.IsAny<string>(), "Profit", It.IsAny<CancellationToken>())).ReturnsAsync(!aiSaysNoFit);

        await engine.HandleIncomingMessageAsync(Phone, "profit last month", default);          // 3 words, a Profit report by rule

        var checkedByAi = flag ? Times.Once() : Times.Never();
        _ai.Verify(a => a.ConfirmCommandMatchAsync("profit last month", "Profit", It.IsAny<CancellationToken>()), checkedByAi);
        // Sent to the order reader only when the flag is on AND the AI said it does not fit.
        var toReader = flag && aiSaysNoFit ? Times.Once() : Times.Never();
        _ai.Verify(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), "profit last month", It.IsAny<CancellationToken>()), toReader);
    }

    [Fact]
    public async Task YesInOwnWords_ToTheDraftQuestion_NeverSaves_EvenWhenTheAiReadsAYes()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await DraftWaitingForYesAsync(db, dynamicAnswers: true);
        _ai.Setup(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiYesNoReading { Answer = "yes", Quote = "bilkul sahi" });

        await engine.HandleIncomingMessageAsync(Phone, "jee bilkul sahi hai", default);

        Assert.Equal(0, await db.Orders.CountAsync());
    }

    [Theory]
    [InlineData("yes", "zaroor zaroor")]     // the quoted words are not in the message
    [InlineData("other", "bilkul sahi")]     // the AI does not read it as a yes
    [InlineData("no", "bilkul sahi")]        // a no never saves
    public async Task YesInOwnWords_IsNotActedOn_WithoutRealProof(string answer, string quote)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await DraftWaitingForYesAsync(db, dynamicAnswers: true);
        _ai.Setup(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiYesNoReading { Answer = answer, Quote = quote });

        await engine.HandleIncomingMessageAsync(Phone, "jee bilkul sahi hai", default);

        Assert.Equal(0, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task YesInOwnWords_DoesNothingNew_WhenTheFlagIsOff()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await DraftWaitingForYesAsync(db, dynamicAnswers: false);
        _ai.Setup(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiYesNoReading { Answer = "yes", Quote = "bilkul sahi" });

        await engine.HandleIncomingMessageAsync(Phone, "jee bilkul sahi hai", default);

        Assert.Equal(0, await db.Orders.CountAsync());
        _ai.Verify(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DynamicYesNo_NeverAppliesToACancelQuestion()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await DraftWaitingForYesAsync(db, dynamicAnswers: true);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);          // order #1 saved
        _ai.Setup(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiYesNoReading { Answer = "yes", Quote = "bilkul sahi" });
        await engine.HandleIncomingMessageAsync(Phone, "cancel 1", default);     // asks to confirm the cancel

        await engine.HandleIncomingMessageAsync(Phone, "jee bilkul sahi hai", default);

        Assert.NotEqual(OrderStatus.Cancelled, (await db.Orders.AsNoTracking().SingleAsync()).Status);
        _ai.Verify(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("suit 5000", false)]
    [InlineData("suit 5000 bas ho gaya", true)]
    public async Task VoiceNote_DoneStep_OnlyEndsSetup_WhenTheSellerSaidTheyAreFinished(string spoken, bool setupEnds)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await VoiceEngineAtAddProductAsync(db, spoken);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), spoken, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "Suit - 5000", "done" } });

        await engine.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.True(await db.Products.AnyAsync(p => p.Name == "Suit" && p.Price == 5000));
        Assert.Equal(setupEnds, (await db.Sellers.AsNoTracking().FirstAsync()).OnboardingComplete);
    }

    [Theory]
    [InlineData("catalog show")]
    [InlineData("show catalog")]
    [InlineData("catalog dikhao")]
    public void Catalog_AcceptsShowVariants(string text) =>
        Assert.Equal(CommandKind.Catalog, CommandParser.TryParse(text)?.Kind);

    private sealed class StubOpenAi(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task OpenAiAssistant_ReadsNewProducts()
    {
        var content = "{\"intent\":\"add_products\",\"is_order_attempt\":false,\"new_products\":[{\"name\":\"Cotton Suit\",\"price\":null},{\"name\":\"Wool Stole\",\"price\":800}]}";
        var body = System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });
        var assistant = new OrderTrackerBot.Infrastructure.Ai.OpenAiOrderAssistant(new HttpClient(new StubOpenAi(body)),
            Microsoft.Extensions.Options.Options.Create(new OrderTrackerBot.Infrastructure.Ai.OpenAiOptions { ApiKey = "k" }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OrderTrackerBot.Infrastructure.Ai.OpenAiOrderAssistant>.Instance, new Mock<IIssueReporter>().Object);

        var analysis = await assistant.AnalyzeMessageAsync(new AiAnalysisContext { BusinessName = "Ayesha", Catalog = new List<AiCatalogItem>() }, "teen chadar aur do stole naye products hain");

        Assert.Equal("add_products", analysis.Intent);
        Assert.Collection(analysis.NewProducts,
            p => { Assert.Equal("Cotton Suit", p.Name); Assert.Null(p.Price); },
            p => { Assert.Equal("Wool Stole", p.Name); Assert.Equal(800m, p.Price); });
    }

    private ConversationEngine VoiceEngine(AppDbContext db, string transcript, Microsoft.Extensions.Logging.ILogger<ConversationEngine>? logger = null, FeatureOptions? features = null)
    {
        _media.Setup(m => m.DownloadAsync("voice-ctx", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[2500], "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), "audio/ogg", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(transcript);
        return new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object, transcriber: transcriber.Object, logger: logger, features: features);
    }

    [Fact]
    public async Task VoiceNote_RefusedRewrite_LogsTheReason_NotTheTranscript()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<ConversationEngine>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<Microsoft.Extensions.Logging.LogLevel>())).Returns(true);
        var voice = VoiceEngine(db, "shirt ki qeemat badal do", logger.Object);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "order 1 advance 777777" }, Actions = { "command" } });
        AiReturns(new AiMessageAnalysis { Intent = "unclear" });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        logger.Verify(l => l.Log(Microsoft.Extensions.Logging.LogLevel.Warning, It.IsAny<Microsoft.Extensions.Logging.EventId>(),
            It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("Voice rewrite refused") && !v.ToString()!.Contains("qeemat")),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task VoiceNote_StepWhoseSpanIsNotInTheTranscript_IsDropped_NotRun()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await SaveSaraFrockOrderAsync(engine, db);
        var voice = VoiceEngine(db, "sara ka order cancel kar do");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "cancel 1" }, Actions = { "command" }, Spans = { "cancel teen sau" } });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Equal(1, await db.Orders.CountAsync(o => o.Status == OrderStatus.Pending));
        Assert.NotEqual(ConversationState.AwaitingVoiceConfirmation, (await db.Sessions.FirstAsync()).State);
        Assert.Contains(_sent, m => m.Contains("samajh nahi aaya", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task VoiceNote_SpanSpelledDifferently_KeepsStepWhenItsAmountWasSaid()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var voice = VoiceEngine(db, "lawn suit 2500 rupay");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "Lawn Suit - 2500" }, Spans = { "pachis sau rupay" } });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.span");

        Assert.DoesNotContain(_sent, m => m.Contains("awaaz mein saaf nahi thi"));
    }

    [Fact]
    public async Task VoiceNote_AmountlessCommand_WithSpellingDifferentSpan_IsKept()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var voice = VoiceEngine(db, "yaar purana order cancel kar do");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "cancel order" }, Spans = { "purana order cancl" } });
        AiReturns(new AiMessageAnalysis { Intent = "unclear" });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.amountless");

        Assert.DoesNotContain(_sent, m => m.Contains("awaaz mein saaf nahi thi"));
    }

    [Fact]
    public async Task VoiceNote_SameRecordingSentAgain_IsNotRunTwice()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var voice = VoiceEngine(db, "500 packaging ka kharcha");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "expense 500 packaging" }, Spans = { "500 packaging" } });
        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.first");
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.again");

        Assert.Equal(1, await db.Expenses.CountAsync());
        Assert.Contains(_sent, m => m.Contains("dobara nahi chalaya gaya"));
    }

    [Fact]
    public async Task VoiceNote_UrduCommandWords_MatchTheEnglishStep()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var voice = VoiceEngine(db, "آرڈر منسوخ کر دو");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "cancel order" }, Spans = { "آرڈر منسوخ" } });
        AiReturns(new AiMessageAnalysis { Intent = "unclear" });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.urdu");

        Assert.DoesNotContain(_sent, m => m.Contains("awaaz mein saaf nahi thi"));
    }

    [Fact]
    public async Task UndoNote_UndoesEverythingTheLastVoiceNoteDid()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var voice = VoiceEngine(db, "500 packaging ka kharcha likh do");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "expense 500 packaging" }, Spans = { "500 packaging" } });
        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.expense");
        Assert.Equal(1, await db.Expenses.CountAsync());

        await engine.HandleIncomingMessageAsync(Phone, "undo note", default);
        await engine.HandleIncomingMessageAsync(Phone, "undo note", default);

        Assert.Equal(0, await db.Expenses.CountAsync());
        Assert.Contains(_sent, m => m.Contains("kaam wapas ho gaye"));
    }

    [Fact]
    public async Task VoiceNote_ReplyToAHandledNote_IsNotRunAgain()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var voice = VoiceEngine(db, "orders aaj dikhao");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "orders today" }, Actions = { "command" } });
        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.first");
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.second", "wamid.first");

        Assert.Contains(_sent, m => m.Contains("pehle wale voice note ke jawab"));
        Assert.DoesNotContain(_sent, m => m.Contains("Maine suna"));
    }

    [Fact]
    public async Task VoiceNote_ReplyToTheNoteThatMadeOneOrder_IsReadAsACorrectionOfThatOrder()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await SaveSaraFrockOrderAsync(engine, db);
        var seller = await db.Sellers.Include(s => s.Session).SingleAsync();
        var log = new ActionLog { SellerId = seller.Id, ActionType = ActionType.OrderEdited, OrderId = 1, PayloadJson = "{}" };
        db.ActionLogs.Add(log);
        await db.SaveChangesAsync();
        var ctx = SessionContextData.FromJson(seller.Session!.ContextJson);
        ctx.ProcessedVoiceNoteIds = new List<string> { "wamid.first" };
        ctx.LastVoiceNoteMessageId = "wamid.first";
        ctx.LastVoiceNoteStartLogId = log.Id - 1;
        ctx.LastVoiceNoteEndLogId = log.Id;
        seller.Session.ContextJson = ctx.ToJson();
        await db.SaveChangesAsync();

        var voice = VoiceEngine(db, "order 1 mein nahi 5 nahi 4");
        AiVoiceContext? seen = null;
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiVoiceContext, string, CancellationToken>((c, _, _) => seen = c)
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "edit order 1" }, Actions = { "command" }, Spans = { "order 1" } });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.second", "wamid.first");

        Assert.DoesNotContain(_sent, m => m.Contains("pehle wale voice note ke jawab"));
        Assert.Contains(_sent, m => m.Contains("Order #1 ki tabdeeli"));
        Assert.Contains("Order #1", seen!.Situation);
    }

    [Theory]
    [InlineData("sara ka order cancel kar do", false)]
    [InlineData("pichla order cancel kar do", true)]
    public async Task VoiceNote_RiskyStep_ShowsTheOrderItWillTouch_AndWarnsWhenTheNameWasNotSpoken(string spoken, bool warns)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await SaveSaraFrockOrderAsync(engine, db);
        var voice = VoiceEngine(db, spoken);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "cancel 1" }, Actions = { "command" }, Spans = { "cancel" } });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx", "wamid.touch");

        Assert.Contains(_sent, m => m.Contains("Order #1 —") && m.Contains("Shirt"));
        Assert.Equal(warns, _sent.Any(m => m.Contains("yeh naam nahi suna gaya")));
    }

    [Fact]
    public async Task VoiceNote_RepeatedStepFromTheSameWords_IsSavedOnce()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await SaveSaraFrockOrderAsync(engine, db);
        var voice = VoiceEngine(db, "sara ka order cancel kar do");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation
            {
                Steps = { "cancel 1", "cancel 1" },
                Actions = { "command", "command" },
                Spans = { "cancel", "cancel" }
            });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        var session = await db.Sessions.FirstAsync();
        Assert.Equal(new[] { "cancel 1" }, SessionContextData.FromJson(session.ContextJson).PendingVoiceSteps!);
    }

    [Fact]
    public async Task VoiceNote_MixedSteps_RunSafeNow_AndParkOnlyRiskyForYes()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await SaveSaraFrockOrderAsync(engine, db);
        var voice = VoiceEngine(db, "orders aaj dikhao aur sara ka order cancel kar do");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "orders today", "cancel 1" }, Actions = { "command", "command" } });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        var session = await db.Sessions.FirstAsync();
        Assert.Equal(ConversationState.AwaitingVoiceConfirmation, session.State);
        Assert.Equal(new[] { "cancel 1" }, SessionContextData.FromJson(session.ContextJson).PendingVoiceSteps!);
        Assert.Equal(1, await db.Orders.CountAsync(o => o.Status == OrderStatus.Pending));
    }

    [Fact]
    public async Task VoiceNote_ChangesWhatOneCustomerWasCharged_UsingRecentOrdersAsContext()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var order = await SaveSaraFrockOrderAsync(engine, db);
        var voice = VoiceEngine(db, "sara ke shirt ki price pandrah sau lagao");
        AiVoiceContext? seen = null;
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiVoiceContext, string, CancellationToken>((c, _, _) => seen = c)
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { $"edit order {order.Id}", "price 1 = 1500", "done" } });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        // A price change waits for YES: nothing is touched yet.
        Assert.Equal(ConversationState.AwaitingVoiceConfirmation, (await db.Sessions.FirstAsync()).State);
        Assert.Contains(_sent, m => m.Contains("Yeh karoon? YES ya NO likhein."));
        Assert.Equal(1800m, (await db.OrderItems.AsNoTracking().FirstAsync(i => i.OrderId == order.Id)).UnitPrice);
        await voice.HandleIncomingMessageAsync(Phone, "yes", default);

        Assert.Contains(seen!.RecentOrders, o => o.Contains($"Order #{order.Id}") && o.Contains("Sara") && o.Contains("1) Shirt x1"));
        Assert.Contains(seen.KnownCustomers, c => c.StartsWith("Sara,") && c.Contains("1 order") && c.Contains($"last Order #{order.Id}"));
        Assert.Equal(1500m, (await db.OrderItems.AsNoTracking().FirstAsync(i => i.OrderId == order.Id)).UnitPrice);
        Assert.Equal(1800m, (await db.Products.AsNoTracking().FirstAsync(p => p.Name == "Shirt")).Price); // the catalog price is only a default
        Assert.Equal(ConversationState.Idle, (await db.Sessions.FirstAsync()).State);
        Assert.Contains(_sent, m => m.Contains("Samjha:") && m.Contains("price 1 = 1500"));
    }

    [Fact]
    public async Task VoiceNote_RiskyActions_SayNo_ChangesNothing()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var order = await SaveSaraFrockOrderAsync(engine, db);
        var voice = VoiceEngine(db, "sara ke shirt ki price pandrah sau lagao");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { $"edit order {order.Id}", "price 1 = 1500", "done" } });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");
        await voice.HandleIncomingMessageAsync(Phone, "no", default);

        Assert.Contains(_sent, m => m.Contains("kuch nahi badla"));
        Assert.Equal(1800m, (await db.OrderItems.AsNoTracking().FirstAsync(i => i.OrderId == order.Id)).UnitPrice);
        Assert.Equal(ConversationState.Idle, (await db.Sessions.FirstAsync()).State);
    }

    [Fact]
    public async Task VoiceNote_RiskyYes_AfterTheOrdersChanged_RunsNothing()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var order = await SaveSaraFrockOrderAsync(engine, db);
        var voice = VoiceEngine(db, "sara ke shirt ki price pandrah sau lagao");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { $"edit order {order.Id}", "price 1 = 1500", "done" } });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");
        var seller = await db.Sellers.FirstAsync();
        db.ActionLogs.Add(new ActionLog { SellerId = seller.Id, ActionType = ActionType.OrderEdited, PayloadJson = "{}" }); // another change lands before the seller says YES
        await db.SaveChangesAsync();
        await voice.HandleIncomingMessageAsync(Phone, "haan", default);

        Assert.Contains(_sent, m => m.Contains("naya kaam ho chuka"));
        Assert.Equal(1800m, (await db.OrderItems.AsNoTracking().FirstAsync(i => i.OrderId == order.Id)).UnitPrice);
        Assert.Equal(ConversationState.Idle, (await db.Sessions.FirstAsync()).State);
    }

    [Fact]
    public async Task VoiceNote_RiskyYes_AfterTheWindow_RunsNothing()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var order = await SaveSaraFrockOrderAsync(engine, db);
        var voice = VoiceEngine(db, "sara ke shirt ki price pandrah sau lagao");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { $"edit order {order.Id}", "price 1 = 1500", "done" } });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");
        var session = await db.Sessions.FirstAsync();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.PendingVoiceParkedAt = DateTime.UtcNow.AddHours(-3);
        session.ContextJson = ctx.ToJson();
        await db.SaveChangesAsync();
        await voice.HandleIncomingMessageAsync(Phone, "haan", default);

        Assert.Contains(_sent, m => m.Contains("expire ho gayi"));
        Assert.Equal(1800m, (await db.OrderItems.AsNoTracking().FirstAsync(i => i.OrderId == order.Id)).UnitPrice);
    }

    [Fact]
    public async Task VoiceNote_SequenceStops_WhenEditModeDidNotOpen()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var order = await SaveSaraFrockOrderAsync(engine, db);
        var voice = VoiceEngine(db, "order nau nau nau ki price pandrah sau lagao");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "edit order 999", "price 1 = 1500", "done" } }); // 999 = "nau nau nau"; no such order

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");
        await voice.HandleIncomingMessageAsync(Phone, "yes", default);

        Assert.Contains(_sent, m => m.Contains("baqi steps nahi chalaye"));
        Assert.Equal(1800m, (await db.OrderItems.AsNoTracking().FirstAsync(i => i.OrderId == order.Id)).UnitPrice);
        Assert.NotEqual(ConversationState.AwaitingOrderEdit, (await db.Sessions.FirstAsync()).State);
    }

    [Fact]
    public async Task Guidance_MidOrder_TellsWhatToDo_AndKeepsTheDraft()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await db.Sessions.FirstAsync()).State);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "kya karun", default);

        Assert.Contains(_sent, m => m.Contains("YES likhein") && m.Contains("voice note"));
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await db.Sessions.FirstAsync()).State);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(1, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task Guidance_AfterTheBasics_GivesTheHelpList()
    {
        using var db = _dbFactory.CreateContext();
        var engine = IndustryEngine(db);
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "skip", "clothing" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "?", default);

        // Name and kind of shop are done, so setup is complete and "?" is a help request for the idle bot.
        Assert.Contains(_sent, m => m.Contains("Zaroori Madad"));
        Assert.Equal(ConversationState.Idle, (await db.Sessions.FirstAsync()).State);
    }

    [Fact]
    public async Task Guidance_WhenIdle_ShowsTheCommandList()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "kaise karun", default);

        Assert.Contains(_sent, m => m.Contains("Zaroori Madad"));
    }

    [Fact]
    public async Task VoiceNote_AskingForHelp_ShowsTheTipForTheCurrentStep()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);
        var voice = VoiceEngine(db, "mujhe samajh nahi aa raha kya bolun");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "kya karun" } });
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Contains(_sent, m => m.Contains("YES likhein"));
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await db.Sessions.FirstAsync()).State);
    }

    // No explicit yes in the note: neither the meaning reading, the rewrite nor spoken agreement may save the order.
    [Theory]
    [InlineData("oye pakka kar de yaar", "yes")]
    [InlineData("oye pakka kar de yaar", "other")]
    [InlineData("theek hai", "yes")]
    [InlineData("ok", "yes")]
    [InlineData("ٹھیک ہے", "yes")]
    public async Task VoiceNote_WithoutAnExplicitYes_KeepsTheDraft(string spoken, string meaning)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);
        var voice = VoiceEngine(db, spoken);
        _ai.Setup(a => a.ClassifyYesNoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(meaning);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "yes" } });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Equal(0, await db.Orders.CountAsync());
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await db.Sessions.FirstAsync()).State);
    }

    [Fact]
    public async Task VoiceNote_YesNoQuestion_OtherAnswer_GoesOnToTheRewrite()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);
        var voice = VoiceEngine(db, "pehle yeh batao ke delivery kab hogi");
        _ai.Setup(a => a.ClassifyYesNoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("other");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "kya karun" } });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Equal(0, await db.Orders.CountAsync());
        _ai.Verify(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task VoiceNote_RoutedCommandWithAnAmountThatWasNotSaid_IsNotRun_EvenWithoutIntentFirst()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var voice = VoiceEngine(db, "petrol ka kharcha likh do");
        // The rewrite gives no step, so the idle fallback asks the intent catalog; the model fills amount = 500, which was never said.
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation());
        _ai.Setup(a => a.RouteIntentAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<OrderTrackerBot.Application.Intents.IntentDefinition>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrderTrackerBot.Application.Intents.IntentRoute("expense.add", new Dictionary<string, string> { ["amount"] = "500", ["note"] = "petrol" }, 0.95));

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Equal(0, await db.Expenses.CountAsync());
    }

    private static FeatureOptions IntentFirst(bool on = true) => new() { VoiceIntentFirst = on, ShortcutButtons = false };

    [Fact]
    public async Task VoiceIntentFirst_ChatRemark_IsNotGivenToTheRewrite()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var voice = VoiceEngine(db, "aaj mausam bohat garam hai", features: IntentFirst());
        _ai.Setup(a => a.ClassifyVoiceKindAsync("aaj mausam bohat garam hai", It.IsAny<CancellationToken>())).ReturnsAsync("chat");

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        _ai.Verify(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        // Nothing is placed from a chat remark, so the idle router fallback does not try either (no extra call, no command from a remark).
        _ai.Verify(a => a.RouteIntentAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<OrderTrackerBot.Application.Intents.IntentDefinition>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(0, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task VoiceIntentFirst_Command_GoesThroughTheIntentCatalog_NotTheRewrite()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var voice = VoiceEngine(db, "paanch sau ka petrol kharcha", features: IntentFirst());
        _ai.Setup(a => a.ClassifyVoiceKindAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("command");
        _ai.Setup(a => a.RouteIntentAsync("paanch sau ka petrol kharcha", It.IsAny<IReadOnlyList<OrderTrackerBot.Application.Intents.IntentDefinition>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrderTrackerBot.Application.Intents.IntentRoute("expense.add", new Dictionary<string, string> { ["amount"] = "500", ["note"] = "petrol" }, 0.95));

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Equal(1, await db.Expenses.CountAsync());
        _ai.Verify(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VoiceIntentFirst_CommandWithAnAmountThatWasNotSaid_IsNotRun()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var voice = VoiceEngine(db, "petrol ka kharcha likh do", features: IntentFirst());
        _ai.Setup(a => a.ClassifyVoiceKindAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("command");
        _ai.Setup(a => a.RouteIntentAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<OrderTrackerBot.Application.Intents.IntentDefinition>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrderTrackerBot.Application.Intents.IntentRoute("expense.add", new Dictionary<string, string> { ["amount"] = "500", ["note"] = "petrol" }, 0.95));

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Equal(0, await db.Expenses.CountAsync()); // 500 was never spoken: the model made it up
    }

    [Theory]
    [InlineData("order")]
    [InlineData("other")]
    [InlineData(null)]
    public async Task VoiceIntentFirst_OrderOtherOrUnavailable_GoesToTheRewriteAsBefore(string? kind)
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var voice = VoiceEngine(db, "Ayesha ke liye do Shirt", features: IntentFirst());
        _ai.Setup(a => a.ClassifyVoiceKindAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(kind);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "catalog" } });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        _ai.Verify(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task VoiceIntentFirst_Off_NeverAsksForTheKind()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var voice = VoiceEngine(db, "aaj mausam bohat garam hai", features: IntentFirst(on: false));
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Question = "Aap kya chahte hain?" });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        _ai.Verify(a => a.ClassifyVoiceKindAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VoiceNote_SafeReads_RunWithoutConfirmation()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var voice = VoiceEngine(db, "aaj ke orders dikhao");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "orders today" } });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.DoesNotContain(_sent, m => m.Contains("Yeh karoon?"));
        Assert.Equal(ConversationState.Idle, (await db.Sessions.FirstAsync()).State);
    }

    [Fact]
    public async Task VoiceNote_WithMissingDetail_AsksAQuestion_AndRunsNothing()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var order = await SaveSaraFrockOrderAsync(engine, db);
        var voice = VoiceEngine(db, "sara ke order mein jo price lagayi woh theek nahi");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Question = "Sara ke order mein Shirt ki price kitni rakhni hai?" });
        var priceBefore = (await db.OrderItems.AsNoTracking().FirstAsync(i => i.OrderId == order.Id)).UnitPrice;

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Contains(_sent, m => m.Contains("❓ Sara ke order mein Shirt ki price kitni rakhni hai?"));
        Assert.Equal(priceBefore, (await db.OrderItems.AsNoTracking().FirstAsync(i => i.OrderId == order.Id)).UnitPrice);
        Assert.Equal(ConversationState.Idle, (await db.Sessions.FirstAsync()).State);
    }

    /// <summary>Live run: "two lawn suit", written "ٹو لان سوٹ" by the speech model, was saved as one piece of an item called "ٹو لان سوٹ".</summary>
    [Fact]
    public async Task VoiceNote_EnglishCountInUrduLetters_ReachesTheAiAsANumber()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var voice = VoiceEngine(db, "یار، ثنا کا آرڈر لکھ لو۔ ٹو لان سوٹ، پرائس چار ہزار ایچ");
        string? read = null;
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiVoiceContext, string, CancellationToken>((_, said, _) => read = said)
            .ReturnsAsync(new AiVoiceInterpretation { Question = "?" });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Contains("2 لان سوٹ", read);
        Assert.DoesNotContain("ٹو", read);
    }

    [Fact]
    public async Task VoiceNote_QuestionWithShortOptions_ShowsTapButtons()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var voice = VoiceEngine(db, "hassan ka order complete kar do");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Question = "Kaunsa status lagana hai?", Options = { "mark 13 delivered", "mark 13 shipped" } });

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        var (body, buttons) = Assert.Single(_buttons);
        Assert.Contains("❓ Kaunsa status lagana hai?", body);
        Assert.Equal(new[] { "mark 13 delivered", "mark 13 shipped" }, buttons);
    }

    [Fact]
    public async Task VoiceNote_QuestionWithLongOptions_ShowsATapList_WithAMenuWayOut()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var voice = VoiceEngine(db, "hassan ka order complete kar do");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Question = "Kaun sa Hassan?", Options = { "mark 12 delivered (Hassan Ali)", "mark 15 delivered (Hassan Raza)" } });
        IReadOnlyList<MenuSection>? sent = null;
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, sections, _) => { _sent.Add(body); sent = sections; })
            .Returns(Task.CompletedTask);

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        var rows = sent!.SelectMany(s => s.Rows).ToList();
        Assert.Equal(new[] { "mark 12 delivered (Hassan Ali)", "mark 15 delivered (Hassan Raza)", "menu" }, rows.Select(r => r.Id));
        Assert.All(rows, r => Assert.True(r.Title.Length <= 24, r.Title));
        Assert.Contains(_sent, m => m.Contains("❓ Kaun sa Hassan?") && m.Contains("Hassan Raza"));
    }

    [Fact]
    public async Task VoiceNote_RewriteThatDropsANumber_AsksAgainAndRunsNothing()
    {
        using var db = _dbFactory.CreateContext();
        const string spoken = "shirt 1800";
        var engine = await VoiceEngineAtAddProductAsync(db, spoken);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), spoken, It.IsAny<CancellationToken>())).ReturnsAsync(new AiVoiceInterpretation { Steps = { "Shirt" } });

        await engine.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.DoesNotContain(_sent, m => m.Contains("Samjha"));
        Assert.False(await db.Products.AnyAsync(p => p.Name == "Shirt"));
        Assert.Contains(_sent, m => m.Contains($"Maine suna:\n\u2068{spoken}\u2069") && m.Contains("alag alag"));
    }

    // The guard's three outcomes: a faithful rewrite runs; a rewrite that changes what was said, and a transcript nothing could read, both ask again.
    // An unavailable AI (no answer at all) keeps the old behaviour: the transcript goes to the deterministic engine.
    [Fact]
    public async Task VoiceNote_FaithfulRewrite_IsRun()
    {
        using var db = _dbFactory.CreateContext();
        const string spoken = "Lawn Suit paanch hazaar";
        var engine = await VoiceEngineAtAddProductAsync(db, spoken);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), spoken, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "Lawn Suit - 5000" } });

        await engine.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Equal(5000m, (await db.Products.SingleAsync(p => p.Name == "Lawn Suit")).Price);
    }

    [Theory]
    [InlineData("Lawn Suit paanch hazaar mat likhna", "Lawn Suit - 5000")]    // a refused amount comes back
    [InlineData("Lawn Suit paanch hazaar se kam", "Lawn Suit - 5000")]        // a comparator is lost
    [InlineData("Lawn Suit paanch hazaar aur delivery", "Lawn Suit - 5000")]  // the delivery part is lost
    public async Task VoiceNote_RewriteThatChangesTheMeaning_IsNotRun_AndTheSellerIsAskedAgain(string spoken, string rewrite)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await VoiceEngineAtAddProductAsync(db, spoken);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), spoken, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { rewrite } });

        await engine.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.False(await db.Products.AnyAsync(p => p.Name == "Lawn Suit"));
        Assert.DoesNotContain(_sent, m => m.Contains("Samjha"));
        Assert.Contains(_sent, m => m.Contains($"Maine suna:\n\u2068{spoken}\u2069") && m.Contains("alag alag"));
    }

    [Fact]
    public async Task VoiceNote_AiAnswersWithNothingUsable_AndTheTranscriptIsNotACommand_AsksAgain()
    {
        using var db = _dbFactory.CreateContext();
        const string spoken = "bhai kuch bhi";
        var engine = await VoiceEngineAtAddProductAsync(db, spoken);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), spoken, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation());

        await engine.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.False(await db.Products.AnyAsync());
        Assert.Contains(_sent, m => m.Contains("samajh nahi aaya", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task VoiceNote_AiUnavailable_TheDeterministicEngineStillReadsTheTranscript()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await VoiceEngineAtAddProductAsync(db, "Shirt 1800");
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), "Shirt 1800", It.IsAny<CancellationToken>()))
            .ReturnsAsync((AiVoiceInterpretation?)null);

        await engine.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Equal(1800m, (await db.Products.SingleAsync(p => p.Name == "Shirt")).Price);
    }

    [Fact]
    public async Task VoiceGreeting_SaysItIsNotUnderstood_AndNeverAsksTheModel()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var voice = VoiceEngine(db, "Hello bhai, kya hogaya?");
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        Assert.Contains(_sent, m => m.Contains("samajh nahi aaya", StringComparison.OrdinalIgnoreCase));
        _ai.Verify(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(0, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task VoiceReadOnlyCommand_RunsAsSpoken_WithoutTheRewrite()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var voice = VoiceEngine(db, "orders today");
        _sent.Clear();

        await voice.HandleAudioMessageAsync(Phone, "voice-ctx");

        _ai.Verify(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(_sent, m => m.Contains("Maine suna"));
    }

    [Theory]
    [InlineData("Hello bhai, kya hogaya?", true)]
    [InlineData("salam", true)]
    [InlineData("Ayesha ka order", false)]
    [InlineData("kya 2 shirt hain", false)]
    [InlineData("Shirt 2 Ayesha", false)]
    [InlineData("order ho gaya?", false)]
    public void IsSmallTalkOnly_OnlyGreetingWords(string transcript, bool expected) =>
        Assert.Equal(expected, ConversationEngine.IsSmallTalkOnly(transcript));

    [Fact]
    public async Task VoiceNote_AtOptionalDetails_SplitIntoSeveralSteps_IsAppliedAsOneAnswer()
    {
        using var db = _dbFactory.CreateContext();
        var setup = IndustryEngine(db);
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "skip" })
            await setup.HandleIncomingMessageAsync(Phone, m, default);
        var seller = await db.Sellers.FirstAsync();
        seller.BusinessType = "Food"; // stale value from an earlier attempt
        await db.SaveChangesAsync();
        var engine = VoiceEngine(db, "سرگودھا کلوتھنگ", features: IndustryFeatures);
        _ai.Setup(a => a.InterpretVoiceAsync(It.IsAny<AiVoiceContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiVoiceInterpretation { Steps = { "Clothing" } });
        _sent.Clear();

        await engine.HandleAudioMessageAsync(Phone, "voice-ctx");

        seller = await db.Sellers.AsNoTracking().FirstAsync();
        // The spoken kind of shop replaces the stale value and completes setup.

        seller = await db.Sellers.AsNoTracking().FirstAsync();
        Assert.Equal("Kapray / Lawn / Boutique", seller.BusinessType);
        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().FirstAsync()).State);
        Assert.Contains(_sent, m => m.Contains("kaise bechte hain"));
    }

    [Fact]
    public async Task CustomerUpdate_ChangesPhoneAndAddress_AndUndoRestores()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await SaveSaraFrockOrderAsync(engine, db);

        await engine.HandleIncomingMessageAsync(Phone, "Sara ka phone 0300-999 8888", default);
        Assert.Contains(_sent, m => m.Contains("Sara ka phone update: 03009998888") && m.Contains("pehle: 03001234567"));
        await engine.HandleIncomingMessageAsync(Phone, "Sara ka address House 5, Gulberg", default);
        var customer = await db.Customers.AsNoTracking().FirstAsync();
        Assert.Equal("03009998888", customer.Phone);
        Assert.Equal("House 5, Gulberg", customer.Address);

        await engine.HandleIncomingMessageAsync(Phone, "undo", default);
        customer = await db.Customers.AsNoTracking().FirstAsync();
        Assert.Null(customer.Address);
        Assert.Equal("03009998888", customer.Phone);
    }

    [Fact]
    public async Task CustomerUpdate_AsksWhichOne_WhenTheNameIsAmbiguous()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var sellerId = (await db.Sellers.FirstAsync()).Id;
        db.Customers.AddRange(
            new OrderTrackerBot.Domain.Entities.Customer { SellerId = sellerId, Name = "Sara Khan", Phone = "03001110000" },
            new OrderTrackerBot.Domain.Entities.Customer { SellerId = sellerId, Name = "Sara Ali", Phone = "03002220000" });
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "Sara ka phone 03009998888", default);
        Assert.Contains(_sent, m => m.Contains("naam ke 2 customers") && m.Contains("Sara Khan (03001110000)") && m.Contains("Sara Ali"));

        await engine.HandleIncomingMessageAsync(Phone, "Sara Ali ka phone 03009998888", default);
        Assert.Equal("03009998888", (await db.Customers.AsNoTracking().FirstAsync(c => c.Name == "Sara Ali")).Phone);
        Assert.Equal("03001110000", (await db.Customers.AsNoTracking().FirstAsync(c => c.Name == "Sara Khan")).Phone);
    }

    [Fact]
    public async Task NewOrder_DefaultsToCod()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));

        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);
        Assert.Contains(_sent, m => m.Contains("Payment: COD (delivery par cash)"));
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        Assert.Equal(OrderPaymentMethod.Cod, (await db.Orders.FirstAsync()).PaymentMethod);
    }

    [Fact]
    public async Task MultipleCustomersInOneMessage_ConfirmAllWithOneYes()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var analysis = Order("Ayesha", "Lawn Suit", 2);
        analysis.AdditionalOrders.Add(new AiOrderDraft
        {
            CustomerName = "Bilal", Phone = "03009876543",
            Items = { new AiOrderItemDraft { ProductName = "Shirt", MatchedCatalogProductName = "Shirt", Quantity = 1 } }
        });
        AiReturns(analysis);

        await engine.HandleIncomingMessageAsync(Phone, "Ayesha 2 suit, Bilal 1 shirt, 03001234567 aur 03009876543", default);
        Assert.Contains(_sent, m => m.Contains("Mujhe 2 alag orders mile"));

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(2, await db.Orders.CountAsync());
        Assert.Contains(_sent, m => m.Contains("2 orders save ho gaye"));
    }

    [Theory]
    [InlineData("stock ka total value")]
    [InlineData("stock value")]
    public async Task StockValue_IsAnsweredFromStockTimesCost(string text)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        db.Products.Add(new Product { SellerId = db.Sellers.First().Id, Name = "Test Shirt", Price = 3600, CostPrice = 2500, StockQty = 4, IsActive = true });
        await db.SaveChangesAsync();
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, text, default);

        // 4 pieces x Rs.2,500 cost = Rs.10,000; a plain report must not need the AI.
        Assert.Contains(_sent, m => m.Contains("10,000"));
        _ai.Verify(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PaidOrder_EditedAboveWhatWasPaid_BecomesUnpaidWithBalance()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Ayesha", "Lawn Suit", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Ayesha 1 lawn suit", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        await engine.HandleIncomingMessageAsync(Phone, "mark 1 paid", default);

        await engine.HandleIncomingMessageAsync(Phone, "edit order 1", default);
        await engine.HandleIncomingMessageAsync(Phone, "1 = 3", default);
        await engine.HandleIncomingMessageAsync(Phone, "done", default);

        var order = await db.Orders.SingleAsync();
        Assert.Equal(PaymentStatus.Unpaid, order.PaymentStatus);
        Assert.True(OrderTrackerBot.Application.Formatting.OrderMoney.Balance(order) > 0);
    }

    [Fact]
    public async Task BulkShipped_DoesNotRevive_CancelledOrder()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Ayesha", "Lawn Suit", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Ayesha 1 lawn suit", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        await engine.HandleIncomingMessageAsync(Phone, "Ayesha 1 lawn suit", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        (await db.Orders.FirstAsync(o => o.Id == 1)).Status = OrderStatus.Cancelled;
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "mark 1 2 shipped", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        var cancelled = await db.Orders.FirstAsync(o => o.Id == 1);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Status);
    }

    [Fact]
    public async Task EditOrder_ForMissingOrderNumber_SaysItIsNotFound()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "edit order 1", default);

        Assert.Contains(_sent, m => m.Contains(OrderTrackerBot.Application.Templates.MessageTemplates.Get("commands.028", 1)));
    }

    [Fact]
    public async Task OffTopic_GetsGracefulRedirect_AndFeedbackIsLoggedAgainstOrder()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        AiReturns(new AiMessageAnalysis { Intent = "off_topic", ClarificationQuestion = "Rest karein!" });
        await engine.HandleIncomingMessageAsync(Phone, "bohat thak gayi hoon aaj", default);
        Assert.Contains(_sent, m => m.Contains("Rest karein!") && m.Contains("menu"));
        Assert.Equal(ConversationState.Idle, (await db.Sessions.FirstAsync()).State);

        AiReturns(Order("Ayesha", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Ayesha, 1 shirt, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        AiReturns(new AiMessageAnalysis
        {
            Intent = "customer_feedback",
            Feedback = new AiCustomerFeedback { CustomerName = "ayesha", Text = "bahut khush thi", Sentiment = "positive" }
        });
        await engine.HandleIncomingMessageAsync(Phone, "ayesha bahut khush thi order se", default);

        var feedback = await db.CustomerFeedbacks.FirstAsync();
        Assert.NotNull(feedback.OrderId);
        Assert.Contains(_sent, m => m.Contains($"Order #{feedback.OrderId} (Ayesha) ka feedback save ho gaya"));
    }

    [Fact]
    public async Task ReceiptScreenshot_MatchesUnpaidOrder_AndMarksPaid()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        var order = await db.Orders.FirstAsync();

        _media.Setup(m => m.DownloadAsync("media-1", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[] { 1 }, "image/jpeg"));
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", Receipt = new AiPaymentReceipt { Amount = 1800, Provider = "JazzCash", TransactionId = "JC9928817" } });

        await engine.HandleImageMessageAsync(Phone, "media-1", null, default);
        Assert.Contains(_buttons, b => b.Body.Contains("Payment receipt mila — Rs.1,800") && b.Buttons.Contains($"Order #{order.Id} - Sara"));

        await engine.HandleIncomingMessageAsync(Phone, $"Order #{order.Id} - Sara", default);
        await db.Entry(order).ReloadAsync();
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
        Assert.NotNull(order.PaidAt);
        Assert.Contains("JC9928817", order.Notes);
    }

    [Fact]
    public async Task ScreenshotOrder_GoesThroughTheNormalConfirmStep()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _media.Setup(m => m.DownloadAsync("media-2", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[] { 1 }, "image/jpeg"));
        var analysis = Order("Ramsha", "Lawn Suit", 2);
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(analysis);

        await engine.HandleImageMessageAsync(Phone, "media-2", null, default);

        Assert.Contains(_sent, m => m.Contains("Screenshot se order parh liya"));
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await db.Sessions.FirstAsync()).State);
    }

    [Fact]
    public async Task DeleteCustomer_HidesFromList_AndRestoreBringsBack()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Bilal", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Bilal, 1 shirt, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        await engine.HandleIncomingMessageAsync(Phone, "delete customer bilal", default);
        Assert.Contains(_sent, m => m.Contains("Bilal (1 orders") && m.Contains("30 din tak restore"));
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.NotNull((await db.Customers.FirstAsync()).DeletedAt);

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "customer list", default);
        Assert.Contains(_sent, m => m.Contains("Abhi koi customer nahi hai"));

        await engine.HandleIncomingMessageAsync(Phone, "restore customer bilal", default);
        Assert.Null((await db.Customers.FirstAsync()).DeletedAt);
        Assert.Contains(_sent, m => m.Contains("Bilal wapas active ho gaya"));
    }

    // The purge of customers deleted over 30 days ago runs with the next confirmed delete. An order row of another seller that points at
    // the purged customer (bad data) must never be deleted with it.
    [Fact]
    public async Task DeleteCustomer_PurgeOfExpiredCustomers_NeverDeletesAnotherSellersOrder()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        int ownOrderId, otherOrderId, expiredId;
        using (var seed = _dbFactory.CreateContext())
        {
            // The foreign key would reject removing the customer while the other seller's order still points at it; off here so only the query's filter protects that order.
            await seed.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF");
            var sellerId = (await seed.Sellers.SingleAsync(s => s.WhatsAppPhoneNumber == Phone)).Id;
            var other = new Seller { WhatsAppPhoneNumber = "923009999999", BusinessName = "Other Shop" };
            var expired = new Customer { SellerId = sellerId, Name = "Purana", DeletedAt = DateTime.UtcNow.AddDays(-40) };
            seed.AddRange(other, expired, new Customer { SellerId = sellerId, Name = "Bilal" });
            await seed.SaveChangesAsync();
            var ownOrder = new Order { SellerId = sellerId, CustomerId = expired.Id };
            var otherOrder = new Order { SellerId = other.Id, CustomerId = expired.Id };
            seed.AddRange(ownOrder, otherOrder);
            await seed.SaveChangesAsync();
            (ownOrderId, otherOrderId, expiredId) = (ownOrder.Id, otherOrder.Id, expired.Id);
        }

        await engine.HandleIncomingMessageAsync(Phone, "delete customer bilal", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        using var check = _dbFactory.CreateContext();
        Assert.False(await check.Customers.AnyAsync(c => c.Id == expiredId));
        Assert.False(await check.Orders.AnyAsync(o => o.Id == ownOrderId));
        Assert.True(await check.Orders.AnyAsync(o => o.Id == otherOrderId));
    }

    [Fact]
    public async Task LoyaltyThreshold_OffersDiscount_AndYesAppliesIt()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleIncomingMessageAsync(Phone, "create loyalty: 2 orders = 10 percent off", default);
        AiReturns(Order("Ayesha", "Lawn Suit", 2));

        await engine.HandleIncomingMessageAsync(Phone, "Ayesha, 2 suit, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        AiReturns(Order("Ayesha", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Ayesha, 1 shirt, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "1", default); // not a duplicate (different product), but answer defensively
        if ((await db.Sessions.FirstAsync()).State == ConversationState.AwaitingOrderConfirmation)
            await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        Assert.Contains(_sent, m => m.Contains("2nd order hai") && m.Contains("10% loyalty discount"));
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        var second = await db.Orders.OrderByDescending(o => o.Id).FirstAsync();
        Assert.Equal(1620m, second.Total);
        Assert.Contains(_sent, m => m.Contains("Loyalty discount lag gaya") && m.Contains("Rs.180 off"));
    }

    [Fact]
    public async Task Undo_AfterNewOrder_CancelsIt()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        await engine.HandleIncomingMessageAsync(Phone, "undo", default);

        Assert.Equal(OrderStatus.Cancelled, (await db.Orders.FirstAsync()).Status);
    }

    [Fact]
    public async Task Broadcast_AsksChannelThenAudience_AndCampaignStatusReports()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(Order("Sara", "Shirt", 1));
        await engine.HandleIncomingMessageAsync(Phone, "Sara, 1 shirt, 03001234567", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        _sender.Setup(s => s.SendTemplateMessageAsync("923001234567", It.IsAny<IReadOnlyList<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        await engine.HandleIncomingMessageAsync(Phone, "naya stock aaya — sab customers ko batao: naye lawn suits available", default);
        Assert.Contains(_buttons, b => b.Body.Contains("Konse channel"));
        await engine.HandleIncomingMessageAsync(Phone, "WhatsApp", default);
        await engine.HandleIncomingMessageAsync(Phone, "1", default);
        Assert.Equal(0, await db.CampaignSends.CountAsync());
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Contains(_sent, m => m.Contains("1 customers ko bheja gaya") && m.Contains("WhatsApp: 1 sent"));

        await engine.HandleIncomingMessageAsync(Phone, "campaign status", default);
        Assert.Contains(_sent, m => m.Contains("Last Campaign") && m.Contains("Bheja gaya: 1 customers ko"));
        Assert.Equal(1, await db.CampaignSends.CountAsync());
    }

    [Fact]
    public async Task Broadcast_AudienceQuestion_RealCommandLeavesIt_AndSendsNothing()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleIncomingMessageAsync(Phone, "sab customers ko batao: naya stock aaya", default);
        await engine.HandleIncomingMessageAsync(Phone, "WhatsApp", default);

        await engine.HandleIncomingMessageAsync(Phone, "menu", default);

        Assert.Contains(_sent, m => m.Contains("Main Menu"));
        Assert.Equal(0, await db.Campaigns.CountAsync());
    }

    [Fact]
    public async Task Broadcast_AudienceQuestion_NonCommandStillCancels()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await engine.HandleIncomingMessageAsync(Phone, "sab customers ko batao: naya stock aaya", default);
        await engine.HandleIncomingMessageAsync(Phone, "WhatsApp", default);

        await engine.HandleIncomingMessageAsync(Phone, "hmm", default);

        Assert.Contains(_sent, m => m.Contains("promotion nahi bheja"));
        Assert.Equal(0, await db.Campaigns.CountAsync());
    }

    [Theory]
    [InlineData("All")]
    [InlineData("7 days")]
    [InlineData("WhatsApp")]
    [InlineData("Sirf orders")]
    public async Task StalePickerTap_WithNoQuestionOpen_SaysSo(string tap)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, tap, default);

        Assert.Contains(_sent, m => m.Contains("purane sawal ka tha"));
    }

    [Fact]
    public async Task StalePickerTap_DoesNotStopARealCommand()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "menu", default);

        Assert.Contains(_sent, m => m.Contains("Main Menu"));
    }

    [Theory]
    [InlineData("pichle hafte kitna bika dekho")]
    [InlineData("aaj kitna bika")]
    [InlineData("kya becha is mahine")]
    public async Task SalesQuestion_IsNotTakenForAPaidOrder(string question)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis { Intent = "unclear" });

        await engine.HandleIncomingMessageAsync(Phone, question, default);

        Assert.DoesNotContain(_sent, m => m.Contains("ki payment mil gayi") || m.Contains("{0}"));
    }

    [Fact]
    public async Task SaleStatement_GetsTheHowToToRecordIt()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        AiReturns(new AiMessageAnalysis { Intent = "unclear" });

        await engine.HandleIncomingMessageAsync(Phone, "Lawn Suit bech diya Sara ko", default);

        Assert.Contains(_sent, m => m.Contains("walkin Gift Box 1"));
        Assert.DoesNotContain(_sent, m => m.Contains("ki payment mil gayi"));
    }

    /// <summary>The weekly summary needs an order in the week; returns a Sunday evening it may go out on.</summary>
    private static async Task<DateTime> ReadyForWeeklySummaryAsync(OrderTrackerBot.Infrastructure.Persistence.AppDbContext db, params OrderTrackerBot.Domain.Entities.Seller[] sellers)
    {
        var sunday = WeeklySummaryScheduleTests.SundayEveningUtc();
        foreach (var s in sellers)
        {
            s.CreatedAt = DateTime.UtcNow.AddDays(-20);
            s.LastWeeklySummaryAt = null;
            var customer = new OrderTrackerBot.Domain.Entities.Customer { SellerId = s.Id, Name = "Sara" };
            db.Customers.Add(customer);
            await db.SaveChangesAsync();
            db.Orders.Add(new OrderTrackerBot.Domain.Entities.Order { SellerId = s.Id, CustomerId = customer.Id, CreatedAt = sunday.AddDays(-2) });
        }
        await db.SaveChangesAsync();
        return sunday;
    }

    [Fact]
    public async Task ScheduledJobs_SendWeeklySummaryOnce_AndTrialReminder()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var seller = await db.Sellers.FirstAsync();
        var sunday = await ReadyForWeeklySummaryAsync(db, seller);
        seller.TrialEndsAt = sunday.AddDays(1.5);
        await db.SaveChangesAsync();

        await engine.RunScheduledJobsAsync(sunday);
        await engine.RunScheduledJobsAsync(sunday);

        Assert.Single(_sent, m => m.Contains("Weekly Summary — Ayesha Collections"));
        Assert.Single(_buttons, b => b.Body.Contains("free trial") && b.Body.Contains("khatam ho raha hai"));
    }

    [Fact]
    public async Task ScheduledSummary_OutsideTheWindow_WaitsForTheSellersNextMessage()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var seller = await db.Sellers.FirstAsync();
        var sunday = await ReadyForWeeklySummaryAsync(db, seller);
        foreach (var log in db.MessageLogs.Where(m => m.Phone == Phone && m.Direction == "inbound")) log.CreatedAt = DateTime.UtcNow.AddDays(-2);
        await db.SaveChangesAsync();
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object);

        await engine.RunScheduledJobsAsync(sunday);

        Assert.DoesNotContain(_sent, m => m.Contains("Weekly Summary — Ayesha Collections"));
        Assert.Single(SessionContextData.FromJson(seller.Session!.ContextJson).PendingNotices!);

        await engine.HandleIncomingMessageAsync(Phone, "hello", default);

        Assert.Contains(_sent, m => m.Contains("jo WhatsApp ki 24 ghante wali window band") && m.Contains("Weekly Summary — Ayesha Collections"));
        Assert.Null(SessionContextData.FromJson(seller.Session.ContextJson).PendingNotices);
    }

    [Fact]
    public async Task ScheduledJobs_OneSellersFailure_DoesNotStopTheOthers_AndIsReported()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var first = await db.Sellers.FirstAsync();
        const string otherPhone = "923009998888";
        var second = new OrderTrackerBot.Domain.Entities.Seller
        {
            WhatsAppPhoneNumber = otherPhone, BusinessName = "Second Shop", OnboardingComplete = true, CreatedAt = DateTime.UtcNow.AddDays(-20),
            Session = new OrderTrackerBot.Domain.Entities.ConversationSession { State = ConversationState.Idle }
        };
        db.Sellers.Add(second);
        // The second shop wrote to the bot recently, so WhatsApp's 24-hour window is open for its weekly summary.
        db.MessageLogs.Add(new MessageLog { Phone = otherPhone, Direction = "inbound", RawText = "hello" });
        await db.SaveChangesAsync();
        var sunday = await ReadyForWeeklySummaryAsync(db, first, second);
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.Is<string>(t => t.Contains("Weekly Summary")), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("WhatsApp down"));
        var issues = new Mock<IIssueReporter>();
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, issues: issues.Object);

        await engine.RunScheduledJobsAsync(sunday);

        _sender.Verify(s => s.SendTextMessageAsync(otherPhone, It.Is<string>(t => t.Contains("Weekly Summary — Second Shop")), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ReportAsync(IssueCodes.ScheduledJobFailed, Phone, It.IsAny<string?>(), It.IsAny<HttpRequestException>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ScheduledJobs_PurgeWebhookClaimsOlderThanAWeek()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        db.ProcessedWebhookMessages.Add(new OrderTrackerBot.Domain.Entities.ProcessedWebhookMessage { MessageId = "old", ProcessedAt = DateTime.UtcNow.AddDays(-8) });
        db.ProcessedWebhookMessages.Add(new OrderTrackerBot.Domain.Entities.ProcessedWebhookMessage { MessageId = "recent", ProcessedAt = DateTime.UtcNow.AddHours(-2) });
        await db.SaveChangesAsync();

        await engine.RunScheduledJobsAsync(DateTime.UtcNow);

        Assert.Equal(new[] { "recent" }, await db.ProcessedWebhookMessages.AsNoTracking().Select(m => m.MessageId).ToArrayAsync());
    }

    [Fact]
    public async Task MessageLog_RecordsInboundAndOutbound()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "catalog", default);

        Assert.True(await db.MessageLogs.AnyAsync(m => m.Direction == "inbound" && m.RawText == "catalog"));
        Assert.True(await db.MessageLogs.AnyAsync(m => m.Direction == "outbound" && m.RawText.Contains("Aapka Product Catalog")));
    }

    [Theory]
    [InlineData("Sugar 5 kg - 500", "Sugar", "kg", 5)]
    [InlineData("Rice 10kg - 1200", "Rice", "kg", 10)]
    [InlineData("Lawn Suit - 3500", "Lawn Suit", "piece", 1)]
    public void ProductLine_SplitsUnitFromName(string line, string name, string unit, decimal qty)
    {
        Assert.True(CommandParser.TryParseProductLine(line, out ProductLine? product));
        Assert.Equal(name, product!.Name);
        Assert.Equal(unit, product.UnitType);
        Assert.Equal(qty, product.UnitQty);
    }

    [Fact]
    public void SchemaPatcher_CreatesTablesAddedAfterFirstDeploy()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE \"Products\" (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL)";
            create.ExecuteNonQuery();
        }
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);

        SqliteSchemaPatcher.Apply(db);

        using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('PriceTiers','Campaigns','CampaignSends','MessageLogs')";
        Assert.Equal(4L, check.ExecuteScalar());
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Products') WHERE name IN ('UnitType','UnitQty')";
        Assert.Equal(2L, check.ExecuteScalar());
    }
}

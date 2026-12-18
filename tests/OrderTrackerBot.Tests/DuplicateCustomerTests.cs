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

// Two customers can share a name (or a word of it). The bot lists them with name and phone and asks which one; it never takes the lowest Id or the busiest.
public class DuplicateCustomerTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private readonly Dictionary<string, TurnAction> _model = new();

    public void Dispose() => _dbFactory.Dispose();

    /// <summary>A shop with the given customers (name, phone), each with one open Shirt order; ids come back in the same order.</summary>
    private async Task<(AppDbContext Db, Func<string, Task> Say, List<Customer> Customers)> ShopAsync(params (string Name, string? Phone)[] people)
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", BusinessType = "Clothing", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        var shirt = new Product { SellerId = seller.Id, Name = "Shirt", Price = 1800 };
        db.Products.Add(shirt);
        var customers = people.Select(p => new Customer { SellerId = seller.Id, Name = p.Name, Phone = p.Phone }).ToList();
        db.Customers.AddRange(customers);
        await db.SaveChangesAsync();
        var hours = 10;
        foreach (var customer in customers)
        {
            var order = new Order { SellerId = seller.Id, CustomerId = customer.Id, CreatedAt = DateTime.UtcNow.AddHours(-hours--), Subtotal = 1800, Total = 1800 };
            order.Items.Add(new OrderItem { ProductId = shirt.Id, ProductNameSnapshot = "Shirt", UnitPrice = 1800, Quantity = 1 });
            db.Orders.Add(order);
        }
        await db.SaveChangesAsync();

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
        }, customers);
    }

    private static async Task<OrderStatus> StatusOf(AppDbContext db, int customerId) =>
        (await db.Orders.AsNoTracking().SingleAsync(o => o.CustomerId == customerId)).Status;

    // ---- delete customer (FindCustomerAsync) ----

    [Fact]
    public async Task Delete_customer_with_the_same_exact_name_lists_both_with_phones_and_deletes_nothing()
    {
        var (db, say, people) = await ShopAsync(("Ali Raza", "03001111111"), ("Ali Raza", "03002222222"));
        using var _ = db;

        await say("delete customer Ali Raza");

        var list = Assert.Single(_sent);
        Assert.Contains("1. Ali Raza · 03001111111", list);
        Assert.Contains("2. Ali Raza · 03002222222", list);
        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);
        Assert.All(await db.Customers.AsNoTracking().ToListAsync(), c => Assert.Null(c.DeletedAt));
    }

    [Fact]
    public async Task Choosing_a_number_from_the_list_deletes_that_customer_after_a_yes()
    {
        var (db, say, people) = await ShopAsync(("Ali Raza", "03001111111"), ("Ali Raza", "03002222222"));
        using var _ = db;
        await say("delete customer Ali Raza");
        _sent.Clear();

        await say("delete customer 2");
        Assert.Contains(_sent, m => m.Contains("Ali Raza"));
        Assert.Equal(ConversationState.AwaitingDeleteCustomerConfirmation, (await db.Sessions.AsNoTracking().SingleAsync()).State);
        await say("yes");

        Assert.Null((await db.Customers.AsNoTracking().SingleAsync(c => c.Id == people[0].Id)).DeletedAt);
        Assert.NotNull((await db.Customers.AsNoTracking().SingleAsync(c => c.Id == people[1].Id)).DeletedAt);
    }

    [Fact]
    public async Task Delete_customer_by_a_partial_name_shared_by_two_customers_asks_which()
    {
        var (db, say, _) = await ShopAsync(("Ali Raza", "03001111111"), ("Ali Hassan", "03002222222"));
        using var _db = db;

        await say("delete customer Ali");

        var list = Assert.Single(_sent);
        Assert.Contains("Ali Raza · 03001111111", list);
        Assert.Contains("Ali Hassan · 03002222222", list);
        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);
    }

    [Fact]
    public async Task Delete_customer_with_one_match_goes_straight_to_the_confirmation()
    {
        var (db, say, _) = await ShopAsync(("Ali Raza", "03001111111"), ("Sara Khan", "03003333333"));
        using var _db = db;

        await say("delete customer Ali");

        Assert.Equal(ConversationState.AwaitingDeleteCustomerConfirmation, (await db.Sessions.AsNoTracking().SingleAsync()).State);
        Assert.DoesNotContain(_sent, m => m.Contains("naam ke"));
    }

    [Fact]
    public async Task An_exact_name_wins_over_a_longer_partial_one_without_asking()
    {
        var (db, say, _) = await ShopAsync(("Ali", "03001111111"), ("Ali Raza", "03002222222"));
        using var _db = db;

        await say("delete customer Ali");

        Assert.Equal(ConversationState.AwaitingDeleteCustomerConfirmation, (await db.Sessions.AsNoTracking().SingleAsync()).State);
    }

    // ---- guided order path (GuideOrderAsync) ----

    [Fact]
    public async Task Cancel_order_for_a_name_shared_by_two_customers_asks_which_customer_first()
    {
        var (db, say, people) = await ShopAsync(("Ali Raza", "03001111111"), ("Ali Hassan", "03002222222"));
        using var _db = db;
        _model["Ali ka order cancel karo"] = new TurnAction { Action = TurnAction.CancelOrder, CustomerName = "Ali" };

        await say("Ali ka order cancel karo");

        var question = Assert.Single(_sent);
        Assert.Contains("Ali Raza · 03001111111", question);
        Assert.Contains("Ali Hassan · 03002222222", question);
        Assert.Equal(OrderStatus.Pending, await StatusOf(db, people[0].Id));
        Assert.Equal(OrderStatus.Pending, await StatusOf(db, people[1].Id));

        await say($"@{people[1].Id}");   // tap Ali Hassan: only that customer's order is the one meant
        await say("yes");

        Assert.Equal(OrderStatus.Pending, await StatusOf(db, people[0].Id));
        Assert.Equal(OrderStatus.Cancelled, await StatusOf(db, people[1].Id));
    }

    [Fact]
    public async Task Two_customers_with_the_identical_name_are_told_apart_by_phone()
    {
        var (db, say, people) = await ShopAsync(("Ali Raza", "03001111111"), ("Ali Raza", "03002222222"));
        using var _db = db;
        _model["Ali Raza ka order cancel karo"] = new TurnAction { Action = TurnAction.CancelOrder, CustomerName = "Ali Raza" };

        await say("Ali Raza ka order cancel karo");
        Assert.Contains("03001111111", Assert.Single(_sent));
        await say($"@{people[0].Id}");
        await say("yes");

        Assert.Equal(OrderStatus.Cancelled, await StatusOf(db, people[0].Id));
        Assert.Equal(OrderStatus.Pending, await StatusOf(db, people[1].Id));
    }

    [Fact]
    public async Task A_name_that_fits_one_customer_does_not_ask_which_customer()
    {
        var (db, say, people) = await ShopAsync(("Ali Raza", "03001111111"), ("Sara Khan", "03003333333"));
        using var _db = db;
        _model["Ali ka order cancel karo"] = new TurnAction { Action = TurnAction.CancelOrder, CustomerName = "Ali" };

        await say("Ali ka order cancel karo");
        await say("yes");

        Assert.DoesNotContain(_sent, m => m.Contains("naam ke"));
        Assert.Equal(OrderStatus.Cancelled, await StatusOf(db, people[0].Id));
        Assert.Equal(OrderStatus.Pending, await StatusOf(db, people[1].Id));
    }

    [Fact]
    public async Task An_order_list_with_two_same_named_customers_shows_their_phones()
    {
        var (db, say, _) = await ShopAsync(("Ali Raza", "03001111111"), ("Ali Raza", "03002222222"), ("Sara Khan", "03003333333"));
        using var _db = db;
        _model["ek order cancel karna hai"] = new TurnAction { Action = TurnAction.CancelOrder };

        await say("ek order cancel karna hai");

        var list = Assert.Single(_sent);
        Assert.Contains("Ali Raza · 03001111111", list);
        Assert.Contains("Ali Raza · 03002222222", list);
        Assert.DoesNotContain("Sara Khan ·", list);   // a name that is not repeated stays as it was
    }
}

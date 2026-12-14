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

// What the understanding call is told (orders, draft, last reference), and what the engine does with its readings: catalog matches by meaning,
// free-form changes to an open draft, confusion, undo, receipts and "that order" references.
public class AiBehaviourTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IAiOrderAssistant> _ai = new(MockBehavior.Loose);
    private readonly Mock<ITurnInterpreter> _turn = new();
    private readonly List<string> _sent = new();
    private readonly List<string> _buttons = new();
    private readonly List<TurnContext> _contexts = new();
    private readonly AppDbContext _db;
    private readonly Seller _seller;

    public AiBehaviourTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, titles, _) => { _sent.Add(b); _buttons.AddRange(titles); })
            .Returns(Task.CompletedTask);
        _db = _dbFactory.CreateContext();
        _seller = new Seller
        {
            WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", BusinessType = "clothing", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle },
        };
        _db.Sellers.Add(_seller);
        _db.SaveChanges();
        _db.Products.Add(new Product { SellerId = _seller.Id, Name = "Men's Cotton Suit", Price = 4000 });
        _db.Products.Add(new Product { SellerId = _seller.Id, Name = "Ladies Lawn Suit", Price = 3500 });
        _db.Customers.Add(new Customer { SellerId = _seller.Id, Name = "Sara Khan", Phone = "03004445566" });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _dbFactory.Dispose();
    }

    private ConversationEngine Engine() => new(_db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(),
        features: new FeatureOptions { ModelFirst = "on", AiFirst = "on", MvpOnly = true, ShortcutButtons = false, ConfirmButtons = false, SuggestionButtons = true },
        turn: _turn.Object);

    private async Task SayAsync(string message, TurnAction understood)
    {
        _turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), message, It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .Callback<TurnContext, string, AiImageInput?, CancellationToken>((c, _, _, _) => _contexts.Add(c))
            .ReturnsAsync(understood);
        _sent.Clear();
        _buttons.Clear();
        await Engine().HandleIncomingMessageAsync(Phone, message, default);
    }

    private static TurnAction OrderFor(string customer, AiOrderItemDraft item) => new()
    {
        Action = TurnAction.CreateOrder,
        Orders = { new AiOrderDraft { CustomerName = customer, Phone = "03004445566", Items = { item } } },
    };

    private SessionContextData Context() => SessionContextData.FromJson(_db.Sellers.Include(s => s.Session).Single().Session!.ContextJson);

    private async Task<PendingOrderData> OpenDraftAsync()
    {
        await SayAsync("Sara Khan 03004445566 ko 1 Men's Cotton Suit", OrderFor("Sara Khan", new AiOrderItemDraft { ProductName = "Men's Cotton Suit" }));
        return Context().PendingOrder!;
    }

    private Order SaveOrder(decimal total = 4000, int daysAgo = 0)
    {
        var order = new Order
        {
            SellerId = _seller.Id, CustomerId = _db.Customers.Single().Id, Total = total, Subtotal = total, CreatedAt = DateTime.UtcNow.AddDays(-daysAgo),
            Items = { new OrderItem { ProductNameSnapshot = "Men's Cotton Suit", Quantity = 1, UnitPrice = total } },
        };
        _db.Orders.Add(order);
        _db.SaveChanges();
        return order;
    }

    // ---- context ----

    [Fact]
    public async Task The_model_sees_shop_type_order_money_dates_and_the_open_draft()
    {
        var order = SaveOrder(daysAgo: 1);
        await OpenDraftAsync();
        await SayAsync("is ka kuch karo", new TurnAction { Action = TurnAction.Clarify, Question = "Kya?" });

        var context = _contexts[^1];
        Assert.False(string.IsNullOrWhiteSpace(context.ShopType));
        var line = Assert.Single(context.RecentOrders, l => l.StartsWith($"#{order.Id} "));
        Assert.Contains("1x Men's Cotton Suit", line);
        Assert.Contains("baqi Rs.4000", line);
        Assert.Contains("yesterday", line);
        Assert.Contains("Sara Khan", context.ActiveDraft);
        Assert.Contains("Men's Cotton Suit", context.ActiveDraft);
    }

    [Fact]
    public async Task The_model_sees_the_last_discussed_order_and_customer()
    {
        var order = SaveOrder();
        await SayAsync($"order {order.Id} dikhao", new TurnAction { Action = TurnAction.ShowOrder, OrderId = order.Id });
        await SayAsync("us ka kuch", new TurnAction { Action = TurnAction.Clarify, Question = "Kya?" });

        Assert.Contains($"#{order.Id}", _contexts[^1].LastDiscussed);
        Assert.Contains("Sara Khan", _contexts[^1].LastDiscussed);
    }

    // ---- "that order" and half payments ----

    [Fact]
    public async Task An_order_pointed_at_without_a_number_is_used_when_the_model_saw_it()
    {
        var order = SaveOrder(daysAgo: 1);
        SaveOrder();
        await SayAsync("kal wala order rehne dein", new TurnAction { Action = TurnAction.CancelOrder, OrderId = order.Id, OrderByReference = true });

        Assert.Contains($"#{order.Id}", string.Concat(_sent));
        Assert.Equal(ConversationState.AwaitingCancelConfirmation, _db.Sellers.Include(s => s.Session).Single().Session!.State);
    }

    [Fact]
    public async Task A_referenced_order_the_model_was_never_shown_is_ignored()
    {
        SaveOrder();
        await SayAsync("wo wala order rehne dein", new TurnAction { Action = TurnAction.CancelOrder, OrderId = 999, OrderByReference = true });

        Assert.NotEqual(ConversationState.AwaitingCancelConfirmation, _db.Sellers.Include(s => s.Session).Single().Session!.State);
    }

    [Fact]
    public async Task Half_the_money_is_worked_out_from_the_balance_and_asked()
    {
        SaveOrder();
        await SayAsync("Sara ne aadhe paise bhijwa diye", new TurnAction { Action = TurnAction.RecordPayment, CustomerName = "Sara Khan", PaidHalf = true });

        Assert.Contains("2,000", string.Concat(_sent));
        Assert.Equal(ConversationState.AwaitingModelStatusConfirmation, _db.Sellers.Include(s => s.Session).Single().Session!.State);
    }

    // ---- catalog matching by meaning ----

    [Fact]
    public async Task A_confident_meaning_match_links_the_catalog_product()
    {
        await SayAsync("Sara Khan 03004445566 ko mardana cotton jora", OrderFor("Sara Khan",
            new AiOrderItemDraft { ProductName = "mardana cotton jora", MatchedCatalogProductName = "Men's Cotton Suit", MatchConfidence = 0.9 }));

        var line = Assert.Single(Context().PendingOrder!.Items);
        Assert.Equal("Men's Cotton Suit", line.ProductName);
        Assert.Equal(4000, line.UnitPrice);
        Assert.Contains(Context().PendingOrder!.Assumed, a => a.Contains("mardana cotton jora"));
    }

    [Fact]
    public async Task An_unsure_meaning_match_offers_two_candidates()
    {
        await SayAsync("Sara Khan 03004445566 ko jora", OrderFor("Sara Khan", new AiOrderItemDraft
        {
            ProductName = "jora", MatchedCatalogProductName = "Men's Cotton Suit", OtherCatalogProductName = "Ladies Lawn Suit", MatchConfidence = 0.7,
        }));

        Assert.Contains("Kya aap ka matlab", string.Concat(_sent));
        Assert.Contains(_buttons, b => b.StartsWith("Men's"));
        Assert.Contains(_buttons, b => b.StartsWith("Ladies"));
        Assert.True(Assert.Single(Context().PendingOrder!.Items).UnitPrice < 0);
    }

    [Fact]
    public async Task A_weak_meaning_match_is_not_linked()
    {
        await SayAsync("Sara Khan 03004445566 ko dupatta", OrderFor("Sara Khan",
            new AiOrderItemDraft { ProductName = "dupatta", MatchedCatalogProductName = "Ladies Lawn Suit", MatchConfidence = 0.3 }));

        Assert.True(Assert.Single(Context().PendingOrder!.Items).UnitPrice < 0);
    }

    // ---- free-form changes to an open draft ----

    private static TurnAction Edit(string op, string? item = null, int? quantity = null, decimal? price = null) => new()
    {
        Action = TurnAction.EditOrder, OrderEdits = { new AiOrderEdit { Op = op, Item = item, Quantity = quantity, Price = price } },
    };

    [Fact]
    public async Task One_more_piece_changes_the_open_draft()
    {
        await OpenDraftAsync();
        await SayAsync("is mein ek aur piece dal do", Edit("add", quantity: 1));

        Assert.Equal(2, Assert.Single(Context().PendingOrder!.Items).Quantity);
        Assert.Empty(_db.Orders);
    }

    [Fact]
    public async Task A_new_price_changes_only_the_draft_line()
    {
        await OpenDraftAsync();
        await SayAsync("yeh suit mehnga kar diya ab 5000 ka hai", Edit("set_price", "suit", price: 5000));

        Assert.Equal(5000, Assert.Single(Context().PendingOrder!.Items).UnitPrice);
        Assert.Equal(4000, _db.Products.Single(p => p.Name == "Men's Cotton Suit").Price);
    }

    [Fact]
    public async Task A_price_the_seller_never_said_is_not_applied()
    {
        await OpenDraftAsync();
        await SayAsync("yeh suit mehnga kar do", Edit("set_price", "suit", price: 5000));

        Assert.Equal(4000, Assert.Single(Context().PendingOrder!.Items).UnitPrice);
    }

    [Fact]
    public async Task The_buyer_can_be_renamed_on_the_open_draft()
    {
        await OpenDraftAsync();
        await SayAsync("customer ka naam Usman kar do", new TurnAction { Action = TurnAction.EditCustomer, Field = "name", Value = "Usman" });

        Assert.Equal("Usman", Context().PendingOrder!.CustomerName);
        Assert.Equal("Sara Khan", _db.Customers.Single().Name);
    }

    // ---- multi-line, confusion, undo, receipt ----

    [Fact]
    public void Free_text_on_several_lines_still_goes_to_the_model()
    {
        Assert.False(ConversationEngine.IsDeterministicAnswer("Sara ka order hai\ndo suit bhej dein"));
        Assert.True(ConversationEngine.IsDeterministicAnswer("haan"));
    }

    [Fact]
    public async Task Confusion_gets_help_for_the_open_step_and_keeps_the_draft()
    {
        await OpenDraftAsync();
        await SayAsync("mujhe samajh nahi aa rahi", new TurnAction { Action = TurnAction.Confused });

        Assert.Contains("Koi baat nahi", string.Concat(_sent));
        Assert.Equal(new[] { "Undo", "Cancel", "Menu" }, _buttons);
        Assert.NotNull(Context().PendingOrder);
    }

    [Fact]
    public async Task Undo_said_in_a_sentence_asks_before_it_runs()
    {
        var order = SaveOrder();
        _db.ActionLogs.Add(new ActionLog { SellerId = _seller.Id, ActionType = ActionType.OrderCreated, OrderId = order.Id, PayloadJson = "{}" });
        _db.SaveChanges();

        await SayAsync("galti ho gayi, wapas kar do", new TurnAction { Action = TurnAction.Undo });
        Assert.NotEqual(OrderStatus.Cancelled, _db.Orders.Single().Status);

        await SayAsync("haan", new TurnAction { Action = TurnAction.ConfirmAction });
        Assert.Equal(OrderStatus.Cancelled, _db.Orders.Single().Status);
    }

    [Fact]
    public async Task A_receipt_asked_in_a_sentence_is_sent_for_the_last_order()
    {
        SaveOrder();
        await SayAsync("pichle order ki parchi bhej dein", new TurnAction { Action = TurnAction.SendReceipt });

        // The test engine has no PDF generator: the receipt handler itself answers, not the "what I can do" fallback.
        Assert.Contains(OrderTrackerBot.Application.Templates.MessageTemplates.Get("branding.001"), _sent);
    }
}

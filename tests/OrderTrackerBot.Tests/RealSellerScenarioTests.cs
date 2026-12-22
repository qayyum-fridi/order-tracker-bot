using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;
using Xunit.Abstractions;

namespace OrderTrackerBot.Tests;

/// <summary>
/// Messages sellers really send. The model's reading is scripted (what a good reading looks like, or a likely wrong one), so these check what the
/// engine does with it: nothing saved before YES, nothing dropped silently. They do not measure the live model.
/// </summary>
public class RealSellerScenarioTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private readonly Dictionary<string, TurnAction> _model = new();
    private readonly Mock<IAiOrderAssistant> _older = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly ITestOutputHelper _output;

    public RealSellerScenarioTests(ITestOutputHelper output) => _output = output;
    public void Dispose() => _dbFactory.Dispose();

    private async Task<(AppDbContext Db, Func<string, Task> Say, Func<string?, Task> Picture)> ShopAsync()
    {
        var db = _dbFactory.CreateContext();
        db.Sellers.Add(new Seller
        {
            WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", BusinessType = "Clothing", OnboardingComplete = true, SalesMode = "delivery",
            Session = new ConversationSession { State = ConversationState.Idle, ContextJson = new SessionContextData().ToJson() },
            Products =
            {
                new Product { Name = "Lawn Suit", Color = "Red", Size = "M", Price = 2200, CostPrice = 1500, StockQty = 10, IsActive = true },
                new Product { Name = "Sugar", UnitType = "kg", UnitQty = 1, Price = 160, StockQty = 50, IsActive = true },
                new Product { Name = "Atta", UnitType = "kg", UnitQty = 10, Price = 1400, StockQty = 4, IsActive = true },
            }
        });
        await db.SaveChangesAsync();

        void Log(string t) { _sent.Add(t); _output.WriteLine("<<< " + t); }
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => Log(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, taps, _) => Log(b + "\n[btn] " + string.Join(" | ", taps))).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, b, _, s, _) => Log(b + "\n[list] " + string.Join(" | ", s.SelectMany(x => x.Rows).Select(r => r.Title)))).Returns(Task.CompletedTask);
        _older.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TurnContext _, string text, AiImageInput? _, CancellationToken _) => _model.GetValueOrDefault(text));
        ConversationEngine Engine() => new(db, _older.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), media: _media.Object, turn: turn.Object,
            features: new FeatureOptions { ModelFirst = "on", MvpOnly = true, ShortcutButtons = false, SuggestionButtons = true });
        return (db,
            async m => { _output.WriteLine(">>> " + m); await Engine().HandleIncomingMessageAsync(Phone, m, default); },
            async c => { _output.WriteLine(">>> [picture] " + c); await Engine().HandleImageMessageAsync(Phone, Guid.NewGuid().ToString(), c, default); });
    }

    private static TurnAction Order(string customer, string? phone, string? address, params (string Said, string? Match, int Qty)[] items) => new()
    {
        Action = TurnAction.CreateOrder,
        Orders = [new AiOrderDraft { CustomerName = customer, Phone = phone, Address = address,
            Items = items.Select(i => new AiOrderItemDraft { ProductName = i.Said, MatchedCatalogProductName = i.Match, Quantity = i.Qty }).ToList() }]
    };

    private const string Forwarded = "Assalam o alaikum bhai\n2 lawn suit chahiye red medium\nName: Ayesha Khan\n0321-4567890\nHouse 14 Block G Johar Town Lahore";

    private async Task OpenAyeshaDraftAsync(Func<string, Task> say)
    {
        _model[Forwarded] = Order("Ayesha Khan", "03214567890", "House 14 Block G Johar Town Lahore", ("lawn suit red medium", "Lawn Suit", 2));
        await say(Forwarded);
    }

    // 1
    [Fact]
    public async Task A_forwarded_customer_block_becomes_one_draft_saved_only_on_yes()
    {
        var (db, say, _) = await ShopAsync();
        using var _d = db;
        await OpenAyeshaDraftAsync(say);
        Assert.Empty(await db.Orders.ToListAsync());
        Assert.Contains("Ayesha Khan", _sent[^1]);
        Assert.Contains("03214567890", _sent[^1]);
        Assert.Contains("4,400", _sent[^1]);
        await say("yes");
        var order = await db.Orders.AsNoTracking().Include(o => o.Items).SingleAsync();
        Assert.Equal((4400m, 2), (order.Total, order.Items.Single().Quantity));
    }

    // 2
    [Fact]
    public async Task Nahi_with_a_correction_changes_the_open_draft_and_keeps_it()
    {
        var (db, say, _) = await ShopAsync();
        using var _d = db;
        await OpenAyeshaDraftAsync(say);
        const string text = "nahi bhai 2 nahi 3 kar do aur advance 1500 likho";
        _model[text] = new TurnAction
        {
            Action = TurnAction.EditOrder, OrderEdits = [new AiOrderEdit { Op = "set_quantity", Quantity = 3 }],
            Also = [new TurnAction { Action = TurnAction.RecordPayment, Amount = 1500 }]
        };
        await say(text);
        Assert.Empty(await db.Orders.ToListAsync());
        await say("yes");
        var order = await db.Orders.AsNoTracking().Include(o => o.Items).SingleAsync();
        Assert.Equal((3, 6600m, 1500m), (order.Items.Single().Quantity, order.Total, order.AmountPaid));
    }

    // 4
    [Fact]
    public async Task Two_requests_in_one_message_are_both_handled()
    {
        var (db, say, _) = await ShopAsync();
        using var _d = db;
        await OpenAyeshaDraftAsync(say);
        await say("yes");
        const string text = "Yar wo Ayesha wala parcel rider ko de diya hai aur ek 500 ka petrol kharcha bhi daal do aaj ka";
        _model[text] = new TurnAction
        {
            Action = TurnAction.UpdateStatus, CustomerName = "Ayesha", Status = "shipped",
            Also = [new TurnAction { Action = TurnAction.RecordExpense, Amount = 500, Value = "petrol" }]
        };
        await say(text);
        await say("yes");
        await say("yes");
        Assert.Equal(OrderStatus.Shipped, (await db.Orders.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(500m, (await db.Expenses.AsNoTracking().SingleAsync()).Amount);
    }

    // 6: the shop counts whole pieces. A reading that rounds 2.5 kg must not pass as if the seller had said it.
    [Fact]
    public async Task A_typed_fraction_is_never_rounded_silently()
    {
        var (db, say, _) = await ShopAsync();
        using var _d = db;
        const string text = "shgr 2.5kg r ata 1 thaila udhar bilal 03001234567";
        _model[text] = Order("bilal", "03001234567", null, ("shgr", "Sugar", 2), ("ata", "Atta", 1));
        await say(text);
        Assert.Contains(_sent, t => t.Contains("2.5"));
        Assert.Empty(await db.Orders.ToListAsync());
    }

    [Fact]
    public async Task A_pack_size_with_a_fraction_is_not_taken_for_a_quantity()
    {
        var (db, say, _) = await ShopAsync();
        using var _d = db;
        (await db.Sellers.SingleAsync()).Products.Add(new Product { Name = "Pepsi", UnitType = "liter", UnitQty = 1.5m, Price = 220, IsActive = true });
        await db.SaveChangesAsync();
        const string text = "Bilal ko 3 Pepsi 1.5L, 03001234567, Saddar Karachi";
        _model[text] = Order("Bilal", "03001234567", "Saddar Karachi", ("Pepsi 1.5L", "Pepsi", 3));
        await say(text);
        await say("yes");
        Assert.Equal(660m, (await db.Orders.AsNoTracking().SingleAsync()).Total);
    }

    // 7
    [Fact]
    public async Task A_handwritten_order_photo_waits_for_confirmation()
    {
        var (db, _, picture) = await ShopAsync();
        using var _d = db;
        _older.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "new_order", IsOrderAttempt = true, Order = Order("Hina", "03331112233", "DHA Lahore", ("lawn suit", "Lawn Suit", 1)).Orders[0] });
        await picture("ye order likh lo");
        Assert.Contains(_sent, t => t.Contains("Hina") && t.Contains("Save"));
        Assert.Empty(await db.Orders.ToListAsync());
    }

    // 9
    [Fact]
    public async Task One_piece_back_from_a_bigger_order_never_returns_the_whole_order_unnoticed()
    {
        var (db, say, _) = await ShopAsync();
        using var _d = db;
        await OpenAyeshaDraftAsync(say);
        await say("yes");
        var order = await db.Orders.SingleAsync();
        order.Status = OrderStatus.Delivered; order.PaymentStatus = PaymentStatus.Paid; order.AmountPaid = order.Total;
        await db.SaveChangesAsync();
        const string text = "Ayesha ne 1 suit wapas kar diya 2200 wapas diye";
        _model[text] = new TurnAction { Action = TurnAction.UpdateStatus, CustomerName = "Ayesha", Status = "returned" };

        await say(text);

        Assert.Equal(OrderStatus.Delivered, (await db.Orders.AsNoTracking().SingleAsync()).Status);
        Assert.Contains("poora order", _sent[^1]);
        Assert.Contains("return Lawn Suit (Red, M) 1 cash", _sent[^1]);
        await say("no");
        await say("return Lawn Suit (Red, M) 1 cash");
        Assert.Equal(9, (await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Lawn Suit")).StockQty); // 10 - 2 + 1
        Assert.Equal(2200m, (await db.CounterReturns.AsNoTracking().SingleAsync()).Amount);
        await say("aaj ka hisaab");
        Assert.Contains(_sent, t => t.Contains("Kul sale (aaj): Rs.2,200"));
    }

    // 10
    [Theory]
    [InlineData(null)]
    [InlineData("good morning")]
    public async Task Orders_works_right_after_an_unrelated_picture(string? caption)
    {
        var (db, say, picture) = await ShopAsync();
        using var _d = db;
        _older.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "off_topic" });
        await picture(caption);
        _sent.Clear();
        await say("orders");
        Assert.Contains("koi order nahi aaya", _sent[^1]);
        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);
    }
}

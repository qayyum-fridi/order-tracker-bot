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
/// The 30 "chaos" messages (typos, slang, corrections, two requests in one). The AI reading is scripted here, so this checks the engine: what a correct
/// reading changes in the shop's records after YES, and that nothing changes when the AI is down. The live model is measured by
/// <c>TurnUnderstandingEval.Chaos_messages_are_understood</c>.
/// </summary>
public class ChaosMessagesTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private readonly ITestOutputHelper _output;
    private TurnAction? _reading;

    public ChaosMessagesTests(ITestOutputHelper output) => _output = output;
    public void Dispose() => _dbFactory.Dispose();

    private static Product P(string name, decimal price, int? stock, string unit = "piece", decimal qty = 1, string? color = null, string? size = null) =>
        new() { Name = name, Price = price, StockQty = stock, UnitType = unit, UnitQty = qty, Color = color, Size = size, IsActive = true };

    private async Task<(AppDbContext Db, Func<string, Task> Say)> ShopAsync(bool draft = false)
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller
        {
            WhatsAppPhoneNumber = Phone, BusinessName = "Bismillah Store", BusinessType = "General", OnboardingComplete = true, SalesMode = "delivery",
            Session = new ConversationSession { State = ConversationState.Idle, ContextJson = new SessionContextData().ToJson() },
            Products =
            {
                P("Lawn Suit", 2200, 20, color: "Red", size: "M"), P("Lawn Suit", 2200, 20, color: "Blue", size: "M"), P("Unstitched 3pc", 3500, 9, color: "Blue"),
                P("Kurti", 1500, 9, color: "Black", size: "L"), P("Kurti", 1500, 7, color: "Black", size: "S"),
                P("Sugar", 160, 50, "kg"), P("Atta", 1400, 10, "kg", 10), P("Atta", 2700, 10, "kg", 20), P("Cooking Oil", 500, 30, "liter"),
                P("Chai Patti", 450, 30), P("Pepsi", 150, 30), P("Ghee", 600, 30, "kg"),
            }
        };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        foreach (var (name, phone, item, total, status, daysAgo) in new[]
        {
            ("Ayesha Khan", "03214567890", "Lawn Suit (Red, M)", 4400m, OrderStatus.Pending, 3), ("Bilal Ahmed", "03001234567", "Ghee", 1200m, OrderStatus.Shipped, 1),
            ("Usman", "03125566778", "Chai Patti", 1800m, OrderStatus.Delivered, 3), ("Zara", "03339876543", "Kurti", 3000m, OrderStatus.Delivered, 7),
        })
        {
            var order = new Order
            {
                SellerId = seller.Id, Status = status, Subtotal = total, Total = total, CreatedAt = DateTime.UtcNow.AddDays(-daysAgo),
                Customer = new Customer { SellerId = seller.Id, Name = name, Phone = phone, Address = "Johar Town Lahore" }
            };
            order.Items.Add(new OrderItem { ProductNameSnapshot = item, UnitPrice = total / 2, Quantity = 2 });
            db.Orders.Add(order);
        }
        await db.SaveChangesAsync();

        void Log(string t) { _sent.Add(t); _output.WriteLine("<<< " + t); }
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => Log(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, taps, _) => Log(b + "\n[btn] " + string.Join(" | ", taps))).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, b, _, s, _) => Log(b + "\n[list] " + string.Join(" | ", s.SelectMany(x => x.Rows).Select(r => r.Title)))).Returns(Task.CompletedTask);
        var older = new Mock<IAiOrderAssistant>();
        older.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _reading);
        async Task Say(string m)
        {
            _output.WriteLine(">>> " + m);
            var engine = new ConversationEngine(db, older.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), turn: turn.Object,
                features: new FeatureOptions { ModelFirst = "on", MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false });
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        }
        if (draft)
        {
            _reading = NewOrder("Hina", "03451112223", "DHA Lahore", ("lawn suit red m", "Lawn Suit (Red, M)", 2));
            await Say("Hina 2 lawn suit red m 03451112223 DHA Lahore");
            _reading = null;
            Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await db.Sessions.AsNoTracking().SingleAsync()).State);
            _sent.Clear();
        }
        return (db, Say);
    }

    private static TurnAction NewOrder(string? customer, string? phone, string? address, params (string Said, string? Match, int Qty)[] items) => new()
    {
        Action = TurnAction.CreateOrder,
        Orders = [new AiOrderDraft { CustomerName = customer, Phone = phone, Address = address,
            Items = items.Select(i => new AiOrderItemDraft { ProductName = i.Said, MatchedCatalogProductName = i.Match, Quantity = i.Qty }).ToList() }]
    };
    private static TurnAction A(string action, string? customer = null, string? status = null, decimal? amount = null, string? value = null, string? period = null, params AiNewProduct[] products) =>
        new() { Action = action, CustomerName = customer, Status = status, Amount = amount, Value = value, Period = period, Products = products.ToList() };
    private static TurnAction Edit(params AiOrderEdit[] edits) => new() { Action = TurnAction.EditOrder, OrderEdits = edits.ToList() };
    private static TurnAction Then(TurnAction first, TurnAction second) { first.Also.Add(second); return first; }

    /// <summary>The interpreter's periods must be keys the reports know: an unknown key shows today under another name.</summary>
    [Fact]
    public void Every_period_the_model_can_return_is_a_known_window()
    {
        var today = OrderTrackerBot.Application.Time.ReportPeriods.Resolve("today", null, DateTime.UtcNow)!;
        Assert.All(TurnAction.Periods.Where(p => p != "today"), p =>
            Assert.NotEqual((today.StartUtc, today.EndUtc), OrderTrackerBot.Application.Time.ReportPeriods.Resolve(ConversationEngine.ModelFirstPeriod(p), null, DateTime.UtcNow) is { } w ? (w.StartUtc, w.EndUtc) : (today.StartUtc, today.EndUtc)));
    }

    /// <summary>A dozen is never one piece, and neither is a pack whose size the seller has saved.</summary>
    [Theory]
    [InlineData("2 pack Chai Patti", null, true)]
    [InlineData("2 packet Chai Patti", null, true)]
    [InlineData("2 dozen Chai Patti", null, false)]
    [InlineData("2 pack Chai Patti", "{\"pack\":\"pack\",\"pack qty\":\"12\"}", false)]
    public async Task A_pack_of_a_per_piece_product_is_one_piece(string line, string? attributes, bool drafted)
    {
        var (db, say) = await ShopAsync();
        using var _d = db;
        (await db.Products.SingleAsync(p => p.Name == "Chai Patti")).AttributesJson = attributes;
        await db.SaveChangesAsync();
        _reading = NewOrder("Hina", "03451112223", "DHA Lahore", ("Chai Patti", "Chai Patti", 2));

        await say($"Hina {line}, 03451112223 DHA Lahore");

        Assert.Equal(drafted, (await db.Sessions.AsNoTracking().SingleAsync()).State == ConversationState.AwaitingOrderConfirmation);
        Assert.Contains(_sent, t => drafted ? t.Contains("-> 2 piece") : t.Contains("ke hisaab se nahi"));
    }

    [Theory]
    [InlineData("Zara 0333-9876543, 1 unstitched 3pc", "03339876543")]
    [InlineData("2, 0333-9876543 Zara", "03339876543")]
    [InlineData("+92 333 9876543, 1 suit", "923339876543")]
    [InlineData("zero teen teen teen nau aath saat che paanch chaar teen", "03339876543")]
    public void A_quantity_next_to_a_phone_is_not_part_of_it(string text, string phone) => Assert.Equal(phone, SpokenNumbers.DictatedPhone(text));

    /// <summary>What the shop's records hold, as one line per fact; the difference before / after is what a message did.</summary>
    private static async Task<HashSet<string>> RecordsAsync(AppDbContext db)
    {
        var facts = new HashSet<string>();
        foreach (var o in await db.Orders.AsNoTracking().Include(o => o.Items).Include(o => o.Customer).ToListAsync())
            facts.Add($"order {o.Customer?.Name} {o.Customer?.Phone} {o.Status} total={o.Total:0} paid={o.AmountPaid:0} {string.Join(" + ", o.Items.Select(i => $"{i.Quantity}x {i.ProductNameSnapshot}"))} (#{o.Id})");
        foreach (var p in await db.Products.AsNoTracking().Where(p => p.IsActive).ToListAsync())
            facts.Add($"product {p.Name} {p.Color}/{p.Size} {p.UnitQty:0.##}{p.UnitType} price={p.Price:0} stock={p.StockQty}");
        foreach (var e in await db.Expenses.AsNoTracking().ToListAsync()) facts.Add($"expense {e.Amount:0} {e.Note}");
        return facts;
    }

    /// <summary>id, open draft?, message, the correct reading, answers that follow, what must be new in the records.</summary>
    private static readonly (string Id, bool Draft, string Text, Func<TurnAction> Reading, string[] Answers, string[] NewFacts)[] Cases =
    {
        ("01", false, "Assalam o alaikum bhai, 2 lawn suit red medium chahiye. Name: Ayesha Khan, 0321-4567890, House 14 Block G Johar Town Lahore",
            () => NewOrder("Ayesha Khan", "03214567890", "House 14 Block G Johar Town Lahore", ("lawn suit red medium", "Lawn Suit (Red, M)", 2)), ["yes"], ["order Ayesha Khan 03214567890 Pending total=4400 paid=0 2x Lawn Suit (Red, M)"]),
        ("02", false, "Salam, 5kg chini, 10kg atta, 2 liter oil bhej dein. Bilal 03001234567",
            () => NewOrder("Bilal", "03001234567", null, ("chini", "Sugar", 5), ("10kg atta", "Atta - 10kg", 1), ("oil", "Cooking Oil", 2)), ["skip", "1", "yes"], ["Pending total=3200 paid=0 5x Sugar + 1x Atta + 2x Cooking Oil"]),
        ("03", false, "Bhai ye order likh lo: Zara 0333-9876543, 1 unstitched 3pc blue, advance 1000 aa gaya hai",
            () => NewOrder("Zara", "03339876543", null, ("unstitched 3pc blue", "Unstitched 3pc (Blue)", 1)).Advance(1000), ["skip", "yes"], ["order Zara 03339876543 Pending total=3500 paid=1000 1x Unstitched 3pc"]),
        ("04", false, "Urgent bhejna hai Kalsoom ko 03451122334 — 3 kurti black large, cash on delivery",
            () => NewOrder("Kalsoom", "03451122334", null, ("kurti black large", "Kurti (Black, L)", 3)), ["skip", "yes"], ["order Kalsoom 03451122334 Pending total=4500 paid=0 3x Kurti (Black, L)"]),
        // Chai Patti is sold per piece here: a pack is counted as one piece, and the confirm card says so.
        ("05", false, "0312 5566778 Usman — 1 thaila atta 20kg aur 2 pack chai patti, udhar par likh lo",
            () => NewOrder("Usman", "03125566778", null, ("atta 20kg", "Atta - 20kg", 1), ("chai patti", "Chai Patti", 2)), ["skip", "yes"], ["order Usman 03125566778 Pending total=3600 paid=0 1x Atta + 2x Chai Patti"]),
        // An order takes whole numbers: the fraction is asked about, never rounded.
        ("06", false, "shgr 2.5kg r ata 1 thaila bilal k naam likh do", () => NewOrder("bilal", null, null, ("shgr", "Sugar", 2), ("ata", "Atta - 10kg", 1)), [], []),
        ("07", false, "2 suit lwnsuit mdim size ayesha ka odr bna do", () => NewOrder("ayesha", null, null, ("lwnsuit mdim", "Lawn Suit", 2)), [], []),
        ("08", false, "chini ka ret kya lga hwa hai abhi", () => A(TurnAction.ShowCatalog, products: new AiNewProduct { Name = "Sugar" }), [], []),
        ("09", false, "aj ka sara khata bta do kitna bna", () => A(TurnAction.ShowSummary, period: "today"), [], []),
        ("10", false, "kis kis k pas udhar baki hai list dikhao", () => A(TurnAction.CodPending, value: TurnAction.OwedByCustomers), [], []),
        ("11", true, "nahi bhai 2 nahi 3 suit kar do", () => Edit(new AiOrderEdit { Op = "set_quantity", Item = "suit", Quantity = 3 }), ["yes"], ["order Hina 03451112223 Pending total=6600 paid=0 3x Lawn Suit (Red, M)"]),
        ("12", true, "nhi ruko pehle advance 1500 likho is mein", () => A(TurnAction.RecordPayment, amount: 1500), ["yes"], ["order Hina 03451112223 Pending total=4400 paid=1500 2x Lawn Suit (Red, M)"]),
        ("13", true, "acha galti ho gayi red nahi blue color karna tha",
            () => Edit(new AiOrderEdit { Op = "remove", Item = "Lawn Suit (Red, M)" }, new AiOrderEdit { Op = "add", Item = "Lawn Suit (Blue, M)", Quantity = 2 }), ["yes"], ["order Hina 03451112223 Pending total=4400 paid=0 2x Lawn Suit (Blue, M)"]),
        ("14", true, "is mein 1 bottle pepsi bhi add kar do sath", () => Edit(new AiOrderEdit { Op = "add", Item = "Pepsi", Quantity = 1 }), ["yes"], ["order Hina 03451112223 Pending total=4550 paid=0 2x Lawn Suit (Red, M) + 1x Pepsi"]),
        ("15", true, "ye bilkul ghalat hai isko khatam karo", () => A(TurnAction.RejectAction), ["Haan, cancel karein"], []),
        ("16", true, "samajh nahi aa raha kya dabana hai", () => A(TurnAction.Confused), ["yes"], ["order Hina 03451112223 Pending total=4400 paid=0 2x Lawn Suit (Red, M)"]),
        ("17", false, "yar wo ayesha wala parcel rider ko de diya hai aur aaj ka 500 petrol kharcha bhi likh lo",
            () => Then(A(TurnAction.UpdateStatus, "Ayesha", "shipped"), A(TurnAction.RecordExpense, amount: 500, value: "petrol")), ["yes", "yes"], ["order Ayesha Khan 03214567890 Shipped", "expense 500 petrol"]),
        ("18", false, "bilal ka order deliver ho gaya hai aur us ne baqi 1200 cash bhi de diya",
            () => Then(A(TurnAction.UpdateStatus, "Bilal", "delivered"), A(TurnAction.RecordPayment, "Bilal", amount: 1200)), ["yes", "yes"], ["order Bilal Ahmed 03001234567 Delivered total=1200 paid=1200"]),
        ("19", false, "sugar ka stock 40 kg kar do aur naya item dal do basmati chawal 320 per kg",
            () => Then(A(TurnAction.SetStock, products: new AiNewProduct { Name = "Sugar", Stock = 40 }), A(TurnAction.AddProduct, products: new AiNewProduct { Name = "Basmati Chawal", Price = 320 })), ["yes", "yes"], ["product Sugar / 1kg price=160 stock=40", "product Basmati Chawal"]),
        ("20", false, "usman ne 1000 udhar wapas kar diya hai aur uska naya order bhi likh lo 2 kg ghee",
            () => Then(A(TurnAction.RecordPayment, "Usman", amount: 1000), NewOrder("Usman", null, null, ("ghee", "Ghee", 2))), ["yes", "skip", "yes"], ["Delivered total=1800 paid=1000", "Pending total=1200 paid=0 2x Ghee"]),
        ("21", false, "300 bijli ka bill aur 150 chai pani ka kharcha daal do aaj ki date mein",
            () => Then(A(TurnAction.RecordExpense, amount: 300, value: "bijli ka bill"), A(TurnAction.RecordExpense, amount: 150, value: "chai pani")), ["yes", "yes"], ["expense 300 bijli", "expense 150 chai pani"]),
        ("22", false, "naya maal aya hai: Lawn 3pc Printed - 2850, stock 15",
            () => A(TurnAction.AddProduct, products: new AiNewProduct { Name = "Lawn 3pc Printed", Price = 2850, Stock = 15 }), ["yes"], ["product Lawn 3pc Printed", "price=2850 stock=15"]),
        ("23", false, "Cooking Oil 1L ki qeemat 540 kar do purani ghalat thi",
            () => A(TurnAction.EditProduct, products: new AiNewProduct { Name = "Cooking Oil 1L", Price = 540 }), ["yes"], ["product Cooking Oil / 1liter price=540"]),
        ("24", false, "godam mein atta 10kg wale 25 thaile aur aa gaye hain",
            () => A(TurnAction.AddStock, products: new AiNewProduct { Name = "Atta 10kg", Stock = 25 }), ["yes"], ["product Atta / 10kg price=1400 stock=35"]),
        ("25", false, "black kurti small size mein kitne piece bache hain", () => A(TurnAction.ShowCatalog, products: new AiNewProduct { Name = "Kurti (Black, S)" }), [], []),
        ("26", false, "ayesha ne 1 suit wapas bhej diya hai usko 2200 wapas de diye", () => A(TurnAction.UpdateStatus, "Ayesha", "returned"), ["no"], []),
        ("27", false, "pichle haftay zara ne kya mangwaya tha", () => A(TurnAction.ShowOrders, "Zara", period: "last_week"), [], []),
        ("28", false, "bhai aaj barish bohat ho rahi hai Lahore mein", () => A(TurnAction.HelpOrChat), [], []),
        ("29", false, "mere liye ek achay se cricket bat ka link bhej do", () => A(TurnAction.OutOfScope), [], []),
        ("30", false, "kal subah 9 baje mujhe alarm laga dena", () => A(TurnAction.OutOfScope), [], []),
    };

    /// <summary>Words the first reply must show, for the messages that only ask.</summary>
    private static readonly Dictionary<string, string> Shows = new()
    {
        ["06"] = "2.5", ["08"] = "160", ["09"] = "hisaab", ["10"] = "4. Bilal", ["15"] = "cancel", ["16"] = "YES", ["25"] = "(stock 7)", ["26"] = "poora order", ["27"] = "Kurti",
    };

    public static IEnumerable<object[]> Ids => Cases.Select(c => new object[] { c.Id });

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task A_correct_reading_does_what_the_seller_asked(string id)
    {
        var (_, draft, text, reading, answers, newFacts) = Cases.Single(c => c.Id == id);
        var (db, say) = await ShopAsync(draft);
        using var _d = db;
        var before = await RecordsAsync(db);

        _reading = reading();
        await say(text);
        _reading = null;
        Assert.NotEmpty(_sent);
        if (Shows.TryGetValue(id, out var shown)) Assert.Contains(_sent, t => t.Contains(shown, StringComparison.OrdinalIgnoreCase));
        foreach (var answer in answers) await say(answer);

        var added = (await RecordsAsync(db)).Except(before).ToList();
        _output.WriteLine("=== new: " + string.Join("\n         ", added));
        if (newFacts.Length == 0) Assert.Empty(added);
        Assert.All(newFacts, f => Assert.Contains(added, a => a.Contains(f, StringComparison.OrdinalIgnoreCase)));
        if (id == "15") Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task With_the_AI_down_nothing_is_guessed_and_an_open_draft_stays(string id)
    {
        var (_, draft, text, _, _, _) = Cases.Single(c => c.Id == id);
        var (db, say) = await ShopAsync(draft);
        using var _d = db;
        var before = await RecordsAsync(db);

        await say(text);

        Assert.NotEmpty(_sent);
        Assert.Empty((await RecordsAsync(db)).Except(before));
        if (draft && id != "15") Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await db.Sessions.AsNoTracking().SingleAsync()).State);
    }
}

internal static class ChaosReading
{
    public static TurnAction Advance(this TurnAction action, decimal amount) { action.Orders[0].AdvancePaid = amount; return action; }
}

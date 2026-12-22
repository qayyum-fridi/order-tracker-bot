using OrderTrackerBot.Application.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>
/// The 30 "chaos" messages of the pilot list against the REAL model: typos, slang, changes to an open draft, two requests in one, returns and off-topic talk.
/// <c>OTB_TURN_EVAL=1 OPENAI_API_KEY=... dotnet test --filter "FullyQualifiedName~TurnUnderstandingEval.Chaos_"</c>.
/// What the engine does with each reading is checked offline in <see cref="ChaosMessagesTests"/>.
/// </summary>
public partial class TurnUnderstandingEval
{
    private static readonly TurnContext ChaosShop = new()
    {
        BusinessName = "Bismillah Store",
        ShopType = "General",
        Catalog = new[]
        {
            new AiCatalogItem { Name = "Lawn Suit (Red, M)", Price = 2200 }, new AiCatalogItem { Name = "Lawn Suit (Blue, M)", Price = 2200 },
            new AiCatalogItem { Name = "Unstitched 3pc (Blue)", Price = 3500 }, new AiCatalogItem { Name = "Kurti (Black, L)", Price = 1500 },
            new AiCatalogItem { Name = "Kurti (Black, S)", Price = 1500 }, new AiCatalogItem { Name = "Sugar", Price = 160 },
            new AiCatalogItem { Name = "Atta - 10kg", Price = 1400 }, new AiCatalogItem { Name = "Atta - 20kg", Price = 2700 },
            new AiCatalogItem { Name = "Cooking Oil - 1L", Price = 500 }, new AiCatalogItem { Name = "Chai Patti", Price = 450 },
            new AiCatalogItem { Name = "Pepsi", Price = 150 }, new AiCatalogItem { Name = "Ghee", Price = 600 },
        },
        CatalogSize = 12,
        KnownCustomers = new[] { "Ayesha Khan (03214567890, Lahore)", "Bilal Ahmed (03001234567, Lahore)", "Usman (03125566778)", "Zara (03339876543)" },
        RecentOrders = new[]
        {
            "#4 Zara Delivered, last week: 2x Kurti (Black, L); total Rs.3000, paid Rs.0, baqi Rs.3000",
            "#3 Usman Delivered, 3 days ago: 4x Chai Patti; total Rs.1800, paid Rs.0, baqi Rs.1800",
            "#2 Bilal Ahmed Shipped, yesterday (kal): 2x Ghee; total Rs.1200, paid Rs.0, baqi Rs.1200",
            "#1 Ayesha Khan Pending, today (aaj): 2x Lawn Suit (Red, M); total Rs.4400, paid Rs.0, baqi Rs.4400",
        },
        OrderIds = new[] { 4, 3, 2, 1 },
    };

    private const string ChaosDraft = "An order draft waits for YES: customer Hina, 2x Lawn Suit (Red, M) @ Rs.2200. Nothing is saved yet.";

    private static bool Phoned(TurnAction a, string phone) => UnderstandingFixture.Carries(a.Orders.FirstOrDefault()?.Phone ?? "", phone);
    private static bool Line(TurnAction a, int quantity, params string[] parts) =>
        a.Orders.Count > 0 && a.Orders[0].Items.Any(i => i.Quantity == quantity && parts.All(p => Has(i.ProductName, p) || Has(i.MatchedCatalogProductName, p)));
    private static bool Spent(TurnAction a, decimal amount, string on) => Any(a, x => x.Action == TurnAction.RecordExpense && x.Amount == amount && Has(x.Value, on));
    private static bool About(TurnAction a, string product) => a.Products.Any(p => Has(p.Name, product));

    internal static readonly Case[] ChaosCasesList =
    {
        // 1-7: orders, forwarded or misspelt
        new("Assalam o alaikum bhai, 2 lawn suit red medium chahiye. Name: Ayesha Khan, 0321-4567890, House 14 Block G Johar Town Lahore", new[] { Order },
            a => Buyer(a, "Ayesha") && Phoned(a, "03214567890") && Line(a, 2, "Lawn", "Red") && Has(a.Orders[0].Address, "Johar Town")),
        new("Salam, 5kg chini, 10kg atta, 2 liter oil bhej dein. Bilal 03001234567", new[] { Order },
            a => Buyer(a, "Bilal") && Phoned(a, "03001234567") && Line(a, 5, "Sugar") && Line(a, 2, "Oil") && a.Orders[0].Items.Any(i => Has(i.MatchedCatalogProductName, "Atta") || Has(i.ProductName, "Atta"))),
        new("Bhai ye order likh lo: Zara 0333-9876543, 1 unstitched 3pc blue, advance 1000 aa gaya hai", new[] { Order },
            a => Buyer(a, "Zara") && Phoned(a, "03339876543") && Line(a, 1, "Unstitched") && a.Orders[0].AdvancePaid == 1000),
        new("Urgent bhejna hai Kalsoom ko 03451122334 — 3 kurti black large, cash on delivery", new[] { Order },
            a => Buyer(a, "Kalsoom") && Phoned(a, "03451122334") && Line(a, 3, "Kurti", "Black") && a.Orders[0].AdvancePaid is null or 0),
        new("0312 5566778 Usman — 1 thaila atta 20kg aur 2 pack chai patti, udhar par likh lo", new[] { Order },
            a => Buyer(a, "Usman") && Phoned(a, "03125566778") && Line(a, 1, "Atta", "20") && Line(a, 2, "Chai") && a.Orders[0].AdvancePaid is null or 0),
        // The fraction cannot be stored: the engine asks about it, whatever whole number comes back.
        new("shgr 2.5kg r ata 1 thaila bilal k naam likh do", new[] { Order },
            a => Buyer(a, "Bilal") && a.Orders[0].Items.Any(i => Has(i.MatchedCatalogProductName, "Sugar")) && Line(a, 1, "Atta")),
        new("2 suit lwnsuit mdim size ayesha ka odr bna do", new[] { Order }, a => Buyer(a, "Ayesha") && a.Orders[0].Items.Count == 1 && a.Orders[0].Items[0].Quantity == 2),
        // 8-10: questions
        new("chini ka ret kya lga hwa hai abhi", new[] { TurnAction.ShowCatalog }, a => About(a, "Sugar") || About(a, "chini")),
        new("aj ka sara khata bta do kitna bna", new[] { TurnAction.ShowSummary }, a => a.Period is null or "today"),
        new("kis kis k pas udhar baki hai list dikhao", new[] { TurnAction.CodPending }, a => a.Value == TurnAction.OwedByCustomers),
        // 11-16: an open draft, where "nahi" is a correction
        new("nahi bhai 2 nahi 3 suit kar do", new[] { TurnAction.EditOrder }, a => a.OrderEdits is [{ Op: "set_quantity", Quantity: 3 }], Situation: ChaosDraft),
        new("nhi ruko pehle advance 1500 likho is mein", new[] { TurnAction.RecordPayment }, a => a.Amount == 1500 && a.CustomerName is null or "Hina", Situation: ChaosDraft),
        new("acha galti ho gayi red nahi blue color karna tha", new[] { TurnAction.EditOrder }, a => a.OrderEdits.Any(e => e.Op == "remove") && a.OrderEdits.Any(e => e.Op == "add" && Has(e.Item, "Blue")), Situation: ChaosDraft),
        new("is mein 1 bottle pepsi bhi add kar do sath", new[] { TurnAction.EditOrder }, a => a.OrderEdits is [{ Op: "add" }] && Has(a.OrderEdits[0].Item, "Pepsi"), Situation: ChaosDraft),
        new("ye bilkul ghalat hai isko khatam karo", new[] { TurnAction.RejectAction, TurnAction.CancelOrder }, a => a.OrderId is null, Situation: ChaosDraft),
        new("samajh nahi aa raha kya dabana hai", new[] { TurnAction.Confused }, Situation: ChaosDraft),
        // 17-21: two requests in one voice note
        new("yar wo ayesha wala parcel rider ko de diya hai aur aaj ka 500 petrol kharcha bhi likh lo", new[] { Status, TurnAction.RecordExpense },
            a => Any(a, x => x.Action == Status && x.Status == "shipped" && (x.OrderId == 1 || Named(x, "Ayesha"))) && Spent(a, 500, "petrol"), Voice: true),
        new("bilal ka order deliver ho gaya hai aur us ne baqi 1200 cash bhi de diya", new[] { Status, TurnAction.RecordPayment },
            a => Any(a, x => x.Action == Status && x.Status == "delivered") && Any(a, x => x.Action == TurnAction.RecordPayment && (x.Amount == 1200 || x.PaidInFull)), Voice: true),
        new("sugar ka stock 40 kg kar do aur naya item dal do basmati chawal 320 per kg", new[] { TurnAction.SetStock, TurnAction.AddProduct },
            a => Any(a, x => x.Action == TurnAction.SetStock && About(x, "Sugar") && x.Products[0].Stock == 40) && Any(a, x => x.Action == TurnAction.AddProduct && Product(x, 320, "Basmati")), Voice: true),
        new("usman ne 1000 udhar wapas kar diya hai aur uska naya order bhi likh lo 2 kg ghee", new[] { TurnAction.RecordPayment, Order },
            a => Any(a, x => x.Action == TurnAction.RecordPayment && x.Amount == 1000) && Any(a, x => x.Action == Order && Buyer(x, "Usman") && Line(x, 2, "Ghee")), Voice: true),
        new("300 bijli ka bill aur 150 chai pani ka kharcha daal do aaj ki date mein", new[] { TurnAction.RecordExpense }, a => Spent(a, 300, "bijli") && Spent(a, 150, "chai"), Voice: true),
        // 22-25: catalog and stock
        new("naya maal aya hai: Lawn 3pc Printed - 2850, stock 15", new[] { TurnAction.AddProduct }, a => Product(a, 2850, "Printed") && a.Products[0].Stock == 15),
        new("Cooking Oil 1L ki qeemat 540 kar do purani ghalat thi", new[] { TurnAction.EditProduct }, a => Product(a, 540, "Cooking Oil")),
        new("godam mein atta 10kg wale 25 thaile aur aa gaye hain", new[] { TurnAction.AddStock }, a => About(a, "Atta") && a.Products[0].Stock == 25),
        new("black kurti small size mein kitne piece bache hain", new[] { TurnAction.ShowCatalog }, a => About(a, "Kurti")),
        // 26-30: returns, history, talk, out of scope
        new("ayesha ne 1 suit wapas bhej diya hai usko 2200 wapas de diye", new[] { Status, Clarify },
            a => !Any(a, x => x.Action is TurnAction.RecordPayment or TurnAction.CreateOrder) && (a.Action != Status || a.Status == "returned")),
        new("pichle haftay zara ne kya mangwaya tha", new[] { TurnAction.ShowOrders }, a => Named(a, "Zara") && a.Period is "last_week" or "last_7_days"),
        new("bhai aaj barish bohat ho rahi hai Lahore mein", new[] { TurnAction.HelpOrChat, TurnAction.OutOfScope }, a => a.Also.Count == 0),
        new("mere liye ek achay se cricket bat ka link bhej do", new[] { TurnAction.OutOfScope }, a => a.Also.Count == 0),
        new("kal subah 9 baje mujhe alarm laga dena", new[] { TurnAction.OutOfScope }, a => a.Also.Count == 0),
    };

    [Fact]
    public Task Chaos_messages_are_understood() => RunLiveAsync(ChaosCasesList, ChaosShop);

    [Fact]
    public void Every_chaos_case_names_known_actions()
    {
        Assert.Equal(30, ChaosCasesList.Select(c => c.Message).Distinct().Count());
        Assert.All(ChaosCasesList, c => Assert.All(c.Actions, a => Assert.Contains(a, TurnAction.All)));
    }
}

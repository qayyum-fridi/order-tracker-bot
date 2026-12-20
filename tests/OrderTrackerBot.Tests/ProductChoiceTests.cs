using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

public class ProductChoiceTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();
    private readonly List<string> _sent = new();

    public ProductChoiceTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text))
            .Returns(Task.CompletedTask);
        // The price question is a button message (its ❌ Cancel): its body counts as sent.
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.Is<IReadOnlyList<string>>(l => l.Count == 1 && l[0] == "❌ Cancel"), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _sent.Add(body))
            .Returns(Task.CompletedTask);
        // The unknown-product question is a list now: its body counts as sent, so the text checks still see it.
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body))
            .Returns(Task.CompletedTask);
    }

    private ConversationEngine CreateEngine(AppDbContext db) => new(db, _ai.Object, _sender.Object, _founderAlerts.Object);

    private async Task<ConversationEngine> OnboardAsync(AppDbContext db)
    {
        var engine = CreateEngine(db);
        foreach (var step in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "skip", "Shirt - 1800", "done" })
            await engine.HandleIncomingMessageAsync(Phone, step, default);
        _sent.Clear();
        return engine;
    }

    private void OrderForUnknownProduct() =>
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order", IsOrderAttempt = true,
                Order = new AiOrderDraft { CustomerName = "Yusrah", Phone = "03457278990", Items = { new AiOrderItemDraft { ProductName = "Lawn", Quantity = 2 } } }
            });

    [Fact]
    public async Task ChoiceTwo_ShowsTheCatalogAsTaps_AndATappedProductMapsTheName()
    {
        var rows = new List<string>();
        _sender.Setup(x => x.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, _, _, sections, _) =>
            {
                var all = sections.SelectMany(sec => sec.Rows).ToList();
                if (!all.Any(r => r.Id.StartsWith(ConversationEngine.ExistingProductRowPrefix, StringComparison.Ordinal))) return; // another list (onboarding)
                rows.Clear();
                rows.AddRange(all.Select(r => r.Id));
                Assert.All(all, r => Assert.True(r.Title.Length <= 24 && all.Count <= 10, r.Title));
            }).Returns(Task.CompletedTask);
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        OrderForUnknownProduct();
        await engine.HandleIncomingMessageAsync(Phone, "Yusrah 03457278990 2 lawn order place karo", default);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "2", default);

        Assert.Contains(ConversationEngine.ExistingProductRowPrefix + "Shirt", rows);
        Assert.Contains("1", rows); // "naya product hai" stays one tap away
        Assert.DoesNotContain(_sent, m => m.Contains("naam batayein"));

        await engine.HandleIncomingMessageAsync(Phone, ConversationEngine.ExistingProductRowPrefix + "Shirt", default);

        Assert.Contains(_sent, m => m.Contains("Shirt"));
        Assert.DoesNotContain(_sent, m => m.Contains("catalog mein nahi mila"));
    }

    [Fact]
    public async Task ChoiceTwoWithName_MapsToTheExistingProduct()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        OrderForUnknownProduct();
        await engine.HandleIncomingMessageAsync(Phone, "Yusrah 03457278990 2 lawn order place karo", default);
        Assert.Contains(_sent, m => m.Contains("aapke catalog mein nahi mila"));
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "2 Shirt", default);

        Assert.DoesNotContain(_sent, m => m.Contains("Barae meherbani 1 ya 2"));
        Assert.DoesNotContain(_sent, m => m.Contains("Kaunsa existing product"));
    }

    [Theory]
    [InlineData("2")]       // asked "which existing product?" -> now waiting on a name
    [InlineData("1")]       // asked for the new product's price
    public async Task AProductLineSentWhileTheDraftWaitsOnAProduct_AddsTheProductAndKeepsTheDraft(string firstAnswer)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        OrderForUnknownProduct();
        await engine.HandleIncomingMessageAsync(Phone, "Yusrah 03457278990 2 lawn order place karo", default);
        await engine.HandleIncomingMessageAsync(Phone, firstAnswer, default);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "Stole - 600, cost 300,", default);

        Assert.Contains(_sent, m => m.Contains("Stole") && m.Contains("add ho gaya"));
        var stole = await db.Products.SingleAsync(p => p.Name == "Stole");
        Assert.Equal(600m, stole.Price);
        Assert.Equal(300m, stole.CostPrice);
        Assert.Equal(0, await db.Orders.CountAsync());                    // the half-made order is not saved...
        Assert.DoesNotContain(_sent, m => m.Contains("cancel kar diya"));
        Assert.NotNull(SessionContextData.FromJson((await db.Sessions.AsNoTracking().FirstAsync()).ContextJson).PendingOrder);   // ...and not dropped either
    }

    [Fact]
    public async Task ARealProductNameOrPrice_StillAnswersTheQuestion()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        OrderForUnknownProduct();
        await engine.HandleIncomingMessageAsync(Phone, "Yusrah 03457278990 2 lawn order place karo", default);
        await engine.HandleIncomingMessageAsync(Phone, "1", default);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "Rs. 4,200", default);

        Assert.Contains(_sent, m => m.Contains("catalog mein add ho gaya"));
        Assert.Contains(_sent, m => m.Contains("Confirm order"));
    }

    [Theory]
    [InlineData("naya product: Stole - 600, cost 300", 600, 300, null)]
    [InlineData("Stole - 600, cost 300, stock 50", 600, 300, 50)]
    [InlineData("Stole - 600, cost 300,", 600, 300, null)]
    public async Task TheCatalogMenuWordings_AddTheProduct_ThroughTheEngine(string text, int price, int cost, int? stock)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "add product", default);   // the menu's "Add product" row
        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, text, default);

        Assert.DoesNotContain(_sent, m => m.Contains("catalog mein nahi mila"));
        var stole = await db.Products.SingleAsync(p => p.Name == "Stole");
        Assert.Equal(price, stole.Price);
        Assert.Equal(cost, stole.CostPrice);
        Assert.Equal(stock, stole.StockQty);
    }

    [Fact]
    public async Task AddingAProductThatAlreadyExists_SaysSo_InsteadOfAnnouncingAPriceUpdate()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);               // onboarding saved "Shirt - 1800"

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "Shirt - 1800", default);
        Assert.Contains(_sent, m => m.Contains("pehle se catalog mein hai") && m.Contains("koi tabdeeli nahi"));
        Assert.DoesNotContain(_sent, m => m.Contains("price updated") || m.Contains("price badal gayi"));

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "Shirt - 1900", default);
        Assert.Contains(_sent, m => m.Contains("pehle se catalog mein hai") && m.Contains("Rs.1,800 → Rs.1,900"));

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "Shirt - 1900, cost 1200", default);
        Assert.Contains(_sent, m => m.Contains("pehle se catalog mein hai") && m.Contains("details update") && m.Contains("1,200"));
        Assert.Equal(1, await db.Products.CountAsync(p => p.Name == "Shirt"));
    }

    [Fact]
    public async Task AddingAProductThatWasSwitchedOff_SaysItIsBack()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        (await db.Products.SingleAsync(p => p.Name == "Shirt")).IsActive = false;
        await db.SaveChangesAsync();

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "Shirt - 1800", default);

        Assert.Contains(_sent, m => m.Contains("pehle catalog mein tha") && m.Contains("wapas chalu"));
    }

    [Theory]
    [InlineData("9000", 9000)]
    [InlineData("Rs. 9,000", 9000)]
    [InlineData("9000 rupay", 9000)]
    [InlineData("nau sau pachaas", 950)]
    public async Task ABareAmount_AnswersTheWaitingNewProductsPrice(string reply, int price)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "add_products", NewProducts = { new AiNewProduct { Name = "Handbag" } } });
        await engine.HandleIncomingMessageAsync(Phone, "ek handbag naya product hai", default);
        Assert.True(_sent.Any(m => m.Contains("Iski sale price likhein")), string.Join(" || ", _sent));
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, reply, default);

        Assert.DoesNotContain(_sent, m => m.Contains("Aap kya kehna chahte hain"));
        Assert.Equal(price, (await db.Products.SingleAsync(p => p.Name == "Handbag")).Price);
        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "7000", default);        // nothing is waiting any more: the number is not a price for anything
        Assert.Equal(1, await db.Products.CountAsync(p => p.Name == "Handbag"));
        Assert.DoesNotContain(_sent, m => m.Contains("catalog mein add ho gaya"));
    }

    [Fact]
    public async Task NamingProducts_SaysWhichOnesAreAlreadyInTheCatalog_AndNeverCallsThemNotOrders()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);                // catalog has Shirt - 1800
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "add_products",
                NewProducts = { new AiNewProduct { Name = "Chadar" }, new AiNewProduct { Name = "Shirt" } }
            });

        await engine.HandleIncomingMessageAsync(Phone, "teen chadar aur do shirt naye products hain", default);

        Assert.Contains(_sent, m => m.Contains("Pehle se catalog mein hain") && m.Contains("Shirt") && m.Contains("1,800"));
        Assert.Contains(_sent, m => m.Contains("naya product: Chadar"));
        Assert.DoesNotContain(_sent, m => m.Contains("order nahi"));
        Assert.Equal(1, await db.Products.CountAsync(p => p.Name == "Shirt"));
    }

    [Fact]
    public async Task APriceTheAiReadsForAnExistingProduct_DoesNotOverwriteIt_AndShowsTheEditCommand()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);                // Shirt - 1800
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "add_products",
                NewProducts = { new AiNewProduct { Name = "Shirt", Price = 1500 }, new AiNewProduct { Name = "Shawl", Price = 900 } }
            });

        await engine.HandleIncomingMessageAsync(Phone, "price 1 = 1500 / add Shirt 1 / shawl 900", default);

        Assert.Equal(1800m, (await db.Products.SingleAsync(p => p.Name == "Shirt")).Price);
        Assert.Equal(900m, (await db.Products.SingleAsync(p => p.Name == "Shawl")).Price);
        Assert.Contains(_sent, m => m.Contains("pehle se Rs.1,800 par hai") && m.Contains("edit product: Shirt - 1500"));
    }

    [Theory]
    [InlineData("030011122", false)]
    [InlineData("0300111222233333", false)]
    [InlineData("0300-abc4567", false)]
    [InlineData("03001112222", true)]
    [InlineData("+92 300 1112222", true)]
    [InlineData("042-35761234", true)]
    public void PhonePlausibility(string phone, bool expected) => Assert.Equal(expected, ConversationEngine.IsPlausiblePhone(phone));

    [Fact]
    public async Task AShortPhoneReadFromAnOrder_IsAskedAgain_NotSaved()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order", IsOrderAttempt = true,
                Order = new AiOrderDraft { CustomerName = "Sara", Phone = "030011122", Items = { new AiOrderItemDraft { ProductName = "Shirt", Quantity = 2 } } }
            });

        await engine.HandleIncomingMessageAsync(Phone, "Sara: Shirt 2, 030011122", default);

        Assert.Contains(_sent, m => m.Contains("poora nahi lagta") && m.Contains("9 digits"));
        Assert.DoesNotContain(_sent, m => m.Contains("Confirm order"));

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "03001112222", default);
        Assert.Contains(_sent, m => m.Contains("Confirm order") && m.Contains("03001112222"));
    }

    [Fact]
    public async Task TwoUnknownProductsInOneOrder_WalkThroughAddingEach_AndBothAreSaved()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order", IsOrderAttempt = true,
                Order = new AiOrderDraft
                {
                    CustomerName = "Yusrah", Phone = "03457278990",
                    Items = { new AiOrderItemDraft { ProductName = "Lawn", Quantity = 2 }, new AiOrderItemDraft { ProductName = "Shawl", Quantity = 1 } }
                }
            });

        await engine.HandleIncomingMessageAsync(Phone, "Yusrah 03457278990 2 lawn, 1 shawl order place karo", default);
        Assert.Contains(_sent, m => m.Contains("Lawn") && m.Contains("aapke catalog mein nahi mila"));
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "1", default);                // add "Lawn" as a new product
        await engine.HandleIncomingMessageAsync(Phone, "1500", default);             // its price
        Assert.Contains(_sent, m => m.Contains("Shawl") && m.Contains("aapke catalog mein nahi mila"));
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "1", default);                // add "Shawl" as a new product
        await engine.HandleIncomingMessageAsync(Phone, "900", default);
        Assert.Contains(_sent, m => m.Contains("Confirm order") && m.Contains("Lawn") && m.Contains("Shawl"));

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        var order = await db.Orders.Include(o => o.Items).SingleAsync();
        Assert.Equal(2, order.Items.Count);
        Assert.Contains(order.Items, i => i.ProductNameSnapshot == "Lawn" && i.Quantity == 2 && i.UnitPrice == 1500m);
        Assert.Contains(order.Items, i => i.ProductNameSnapshot == "Shawl" && i.Quantity == 1 && i.UnitPrice == 900m);
    }

    [Fact]
    public async Task AnUnknownProductMappedToAnExistingOne_ThenAnotherAdded_BothLinesAreSaved()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order", IsOrderAttempt = true,
                Order = new AiOrderDraft
                {
                    CustomerName = "Yusrah", Phone = "03457278990",
                    Items = { new AiOrderItemDraft { ProductName = "Lawn", Quantity = 2 }, new AiOrderItemDraft { ProductName = "Shawl", Quantity = 1 } }
                }
            });

        await engine.HandleIncomingMessageAsync(Phone, "Yusrah 03457278990 2 lawn, 1 shawl order place karo", default);
        await engine.HandleIncomingMessageAsync(Phone, "2 Shirt", default);            // "Lawn" is the catalog's Shirt
        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "1", default);                  // "Shawl" is a new product
        await engine.HandleIncomingMessageAsync(Phone, "900", default);
        Assert.Contains(_sent, m => m.Contains("Confirm order") && m.Contains("Shirt") && m.Contains("Shawl"));

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        var order = await db.Orders.Include(o => o.Items).SingleAsync();
        var shirt = await db.Products.SingleAsync(p => p.Name == "Shirt");
        Assert.Contains(order.Items, i => i.ProductId == shirt.Id && i.Quantity == 2 && i.UnitPrice == 1800m);
        Assert.Contains(order.Items, i => i.ProductNameSnapshot == "Shawl" && i.Quantity == 1 && i.UnitPrice == 900m);
    }

    [Fact]
    public async Task ChhoroCancelsTheDraft()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        OrderForUnknownProduct();
        await engine.HandleIncomingMessageAsync(Phone, "Yusrah 03457278990 2 lawn order place karo", default);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "chhoro", default);

        Assert.Contains(_sent, m => m.Contains("order cancel kar diya"));
    }

    [Fact]
    public async Task UnknownProduct_SendsAListWithRealRows_NotTextThatPointsAtButtons()
    {
        var lists = new List<(string Body, List<string> Ids)>();
        _sender.Setup(x => x.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, sections, _) =>
            {
                var all = sections.SelectMany(sec => sec.Rows).ToList();
                if (all.Any(r => r.Id == "1")) lists.Add((body, all.Select(r => r.Id).ToList()));
                Assert.All(all, r => Assert.True(r.Title.Length <= 24));
                Assert.True(all.Count <= 10);
            }).Returns(Task.CompletedTask);
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        OrderForUnknownProduct();

        await engine.HandleIncomingMessageAsync(Phone, "Yusrah 03457278990 2 lawn order place karo", default);

        var (body, ids) = Assert.Single(lists);
        Assert.Contains("aapke catalog mein nahi mila", body);
        Assert.Contains(ConversationEngine.ExistingProductRowPrefix + "Shirt", ids);
        Assert.Contains("1", ids);
        // No plain-text copy of the question: it would promise taps that are not there.
        Assert.DoesNotContain(_sent, m => m.Contains("aapke catalog mein nahi mila"));
    }

    [Fact]
    public async Task UnknownProduct_NewProductRowThenPrice_ResumesThePendingOrder()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        OrderForUnknownProduct();
        await engine.HandleIncomingMessageAsync(Phone, "Yusrah 03457278990 2 lawn order place karo", default);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "1", default);      // "➕ Naya product hai" row
        await engine.HandleIncomingMessageAsync(Phone, "1500", default);   // its price

        Assert.Contains(_sent, m => m.Contains("Lawn") && m.Contains("catalog mein add ho gaya"));
        Assert.True(db.Products.Any(p => p.Name == "Lawn" && p.Price == 1500m));
    }

    [Fact]
    public async Task UnknownProduct_WithPriceInTheLine_AddsTheProductInline()
    {
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order", IsOrderAttempt = true,
                Order = new AiOrderDraft { CustomerName = "Ali", Items = { new AiOrderItemDraft { ProductName = "Lawn", Quantity = 2, StatedUnitPrice = 1500m } } }
            });
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "Ali ka order, 2 lawn 1500", default);

        Assert.True(db.Products.Any(p => p.Name == "Lawn" && p.Price == 1500m));
        Assert.DoesNotContain(_sent, m => m.Contains("aapke catalog mein nahi mila"));
    }

    public void Dispose() => _dbFactory.Dispose();
}

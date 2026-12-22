using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using Xunit;

namespace OrderTrackerBot.Tests;

// The "this product will be saved like this" screen, in all three languages.
public class ProductConfirmScreenTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly List<string> _sent = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();

    public ProductConfirmScreenTests()
    {
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
    }

    public void Dispose() => _dbFactory.Dispose();

    private async Task SendAsync(params string[] messages)
    {
        foreach (var message in messages)
        {
            using var db = _dbFactory.CreateContext();
            var engine = new ConversationEngine(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(),
                features: new FeatureOptions { IndustryQuestion = true, OldDataImport = false, ProductConfirmation = true, DynamicAnswers = _dynamicAnswers });
            await engine.HandleIncomingMessageAsync(Phone, message, default);
        }
    }

    private bool _dynamicAnswers;

    private async Task PreviewAsync(string language, string line)
    {
        await SendAsync("hi", language, "1", "Ayesha Collections", "skip", "1");
        _sent.Clear();
        await SendAsync(line);
    }

    [Theory]
    [InlineData("Roman Urdu", "Aapka product in tafseelat ke saath save hoga", "• Catalog mein naya product", "• Product: Lawn Suit", "• Price: Rs.3,500", "• Stock: 10", "Profit ka sahi hisaab")]
    [InlineData("English", "Your product will be saved with the following details", "• New product — not already in the catalog", "• Product: Lawn Suit", "• Price: Rs.3,500", "• Stock: 10", "purchase price")]
    [InlineData("اردو", "آپ کی پروڈکٹ درج ذیل تفصیلات کے ساتھ محفوظ ہوگی", "• کیٹلاگ میں نئی پروڈکٹ", "• پروڈکٹ: Lawn Suit", "• قیمت: Rs.3,500", "• اسٹاک: 10", "خریداری کی قیمت")]
    public async Task Preview_IsOneMessageInTheSellersLanguage(string language, string heading, string newProductBullet,string name, string price, string stock, string cost)
    {
        await PreviewAsync(language, "Lawn Suit - 3500, stock 10");

        var body = Assert.Single(_sent);
        foreach (var part in new[] { heading, name, price, stock, cost, "✅ Save", "❌ Cancel", "\"yes\"", "cost 1400" })
            Assert.Contains(part, body);
        // The heading already says the product will be saved: no "new product" bullet.
        Assert.DoesNotContain(newProductBullet, body);
        Assert.True(body.Length <= 1024, $"{body.Length}");
    }

    [Theory]
    [InlineData("Roman Urdu", 1400, "• Cost: Rs.1,400\n• Profit: Rs.2,100")]
    [InlineData("Roman Urdu", 4000, "• Cost: Rs.4,000\n• Nuksan: Rs.500")]
    [InlineData("Roman Urdu", 3500, "• Cost: Rs.3,500\n• Profit: Rs.0")]
    [InlineData("English", 1400, "• Cost: Rs.1,400\n• Profit: Rs.2,100")]
    [InlineData("English", 4000, "• Cost: Rs.4,000\n• Loss: Rs.500")]
    [InlineData("اردو", 1400, "• خریداری قیمت: Rs.1,400\n• منافع: Rs.2,100")]
    [InlineData("اردو", 4000, "• خریداری قیمت: Rs.4,000\n• نقصان: Rs.500")]
    public async Task Cost_ShowsTheMarginRightBelowIt(string language, int cost, string rows)
    {
        await PreviewAsync(language, "Lawn Suit - 3500, stock 10");
        _sent.Clear();

        await SendAsync($"cost {cost}");

        Assert.Contains(rows, Assert.Single(_sent));
    }

    [Fact]
    public async Task NoCost_ShowsNoMarginRow()
    {
        await PreviewAsync("Roman Urdu", "Lawn Suit - 3500, stock 10");

        var body = Assert.Single(_sent);
        Assert.DoesNotContain("• Profit:", body);
        Assert.DoesNotContain("• Nuksan:", body);
    }

    [Fact]
    public async Task CostBeforeSave_IsShownAndStored_AndNotAskedAgain()
    {
        await PreviewAsync("Roman Urdu", "Lawn Suit - 3500, stock 10");
        _sent.Clear();

        await SendAsync("cost 1400");

        var body = Assert.Single(_sent);
        Assert.Contains("• Cost: Rs.1,400", body);
        Assert.DoesNotContain(MessageTemplates.Get("product.cost.ask"), body);

        await SendAsync("YES", "yes");
        using var db = _dbFactory.CreateContext();
        var product = await db.Products.SingleAsync();
        Assert.Equal((3500m, 1400m, 10), (product.Price, product.CostPrice, product.StockQty));
    }

    [Fact]
    public async Task OtherReply_KeepsTheProductWaiting_AndAYesStillSavesIt()
    {
        await PreviewAsync("Roman Urdu", "Lawn Suit - 3500");

        await SendAsync("maybe");

        Assert.DoesNotContain(MessageTemplates.Get("product.pending.dropped", "Lawn Suit"), _sent);
        using (var db = _dbFactory.CreateContext()) Assert.Equal(0, await db.Products.CountAsync());

        await SendAsync("yes");
        using var saved = _dbFactory.CreateContext();
        Assert.Equal("Lawn Suit", (await saved.Products.SingleAsync()).Name);
    }

    // A new request is not small talk: it leaves the card, says so, and runs.
    [Theory]
    [InlineData("orders today")]
    [InlineData("catalog")]
    [InlineData("menu")]
    [InlineData("naya order")]
    public async Task ACommand_StillLeavesTheWaitingProduct(string command)
    {
        await PreviewAsync("Roman Urdu", "Lawn Suit - 3500");

        await SendAsync(command);

        Assert.Contains(MessageTemplates.Get("product.pending.dropped", "Lawn Suit"), _sent);
    }

    // Words that name the save do what the Save button does.
    [Theory]
    [InlineData("save")]
    [InlineData("Save karo")]
    [InlineData("save kar do")]
    public async Task WordsThatNameTheSave_SaveTheProduct(string answer)
    {
        await PreviewAsync("Roman Urdu", "Lawn Suit - 3500");

        await SendAsync(answer);

        using var db = _dbFactory.CreateContext();
        Assert.Equal("Lawn Suit", (await db.Products.SingleAsync()).Name);
    }

    [Theory]
    [InlineData("ok")]            // agreement is never a save, the same as at an order draft
    [InlineData("sahi hai")]
    [InlineData("theek hai")]
    [InlineData("kar do")]
    [InlineData("bilkul")]
    [InlineData("yes please")]
    [InlineData("ٹھیک ہے")]
    [InlineData("save nahi")]
    [InlineData("kar do maybe")]
    public async Task NotAYes_DoesNotSave(string answer)
    {
        await PreviewAsync("Roman Urdu", "Lawn Suit - 3500");

        await SendAsync(answer);

        using var db = _dbFactory.CreateContext();
        Assert.Equal(0, await db.Products.CountAsync());
    }

    [Fact]
    public async Task AnAnswerInOtherWords_ReadAsYesByTheAi_DoesNotSave_AndKeepsTheProduct()
    {
        _dynamicAnswers = true;
        _ai.Setup(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), "bilkul save kar dijiye", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiYesNoReading { Answer = "yes", Quote = "save kar dijiye" });
        await PreviewAsync("Roman Urdu", "Lawn Suit - 3500");

        await SendAsync("bilkul save kar dijiye");
        using (var db = _dbFactory.CreateContext()) Assert.Equal(0, await db.Products.CountAsync());

        await SendAsync("yes");
        using var saved = _dbFactory.CreateContext();
        Assert.Equal("Lawn Suit", (await saved.Products.SingleAsync()).Name);
    }

    [Fact]
    public async Task AnAiReading_WhoseQuoteIsNotInTheMessage_IsNotTrusted()
    {
        _dynamicAnswers = true;
        _ai.Setup(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiYesNoReading { Answer = "yes", Quote = "haan zaroor" });
        await PreviewAsync("Roman Urdu", "Lawn Suit - 3500");

        await SendAsync("bilkul save kar dijiye");

        using var db = _dbFactory.CreateContext();
        Assert.Equal(0, await db.Products.CountAsync());
    }

    [Fact]
    public async Task AnAiNo_AsksBeforeDroppingTheProduct()
    {
        _dynamicAnswers = true;
        _ai.Setup(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiYesNoReading { Answer = "no", Quote = "rehne dijiye" });
        await PreviewAsync("Roman Urdu", "Lawn Suit - 3500");

        await SendAsync("is ko rehne dijiye");

        using var db = _dbFactory.CreateContext();
        Assert.Equal(0, await db.Products.CountAsync());
        Assert.Contains(_sent, m => m.Contains(MessageTemplates.Get("midflow.cancelask")));
        Assert.DoesNotContain(MessageTemplates.Get("commands.051"), _sent);

        await SendAsync(ConversationEngine.CancelDraftTap);
        Assert.Contains(MessageTemplates.Get("commands.051"), _sent);
    }

    [Theory]
    [InlineData("price 3800", "• Price: Rs.3,800", 3800, 10)]
    [InlineData("Price: 3,800", "• Price: Rs.3,800", 3800, 10)]
    [InlineData("qeemat 3800", "• Price: Rs.3,800", 3800, 10)]
    [InlineData("rate Rs. 3800", "• Price: Rs.3,800", 3800, 10)]
    [InlineData("stock 20", "• Stock: 20", 3500, 20)]
    [InlineData("Stock: 20", "• Stock: 20", 3500, 20)]
    [InlineData("maal 20", "• Stock: 20", 3500, 20)]
    [InlineData("tadaad 20", "• Stock: 20", 3500, 20)]
    [InlineData("tadad: 20", "• Stock: 20", 3500, 20)]
    [InlineData("تعداد 20", "• Stock: 20", 3500, 20)]
    [InlineData("20 adad", "• Stock: 20", 3500, 20)]
    [InlineData("20 adad hain", "• Stock: 20", 3500, 20)]
    [InlineData("20 عدد ہیں", "• Stock: 20", 3500, 20)]
    public async Task PriceOrStockCorrection_IsShownAgain_AndSavedOnYes(string correction, string shown, int price, int stock)
    {
        await PreviewAsync("Roman Urdu", "Lawn Suit - 3500, stock 10");
        _sent.Clear();

        await SendAsync(correction);

        var body = Assert.Single(_sent);
        Assert.Contains(shown, body);
        Assert.DoesNotContain(MessageTemplates.Get("product.pending.dropped", "Lawn Suit"), body);

        await SendAsync("yes");
        using var db = _dbFactory.CreateContext();
        var product = await db.Products.SingleAsync();
        Assert.Equal((price, stock), ((int)product.Price, product.StockQty));
    }

    [Fact]
    public async Task PriceCorrection_AppliesToEverySizeOfTheSameProduct()
    {
        await PreviewAsync("Roman Urdu", "Kurta - 2200, size S/M/L");

        await SendAsync("price 2500", "yes");

        using var db = _dbFactory.CreateContext();
        var products = await db.Products.ToListAsync();
        Assert.Equal(3, products.Count);
        Assert.All(products, p => Assert.Equal(2500m, p.Price));
    }

    [Theory]
    [InlineData("price 0")]
    [InlineData("price abc")]
    [InlineData("stock -5")]
    public async Task NotAUsableNumber_IsNotACorrection(string answer)
    {
        await PreviewAsync("Roman Urdu", "Lawn Suit - 3500");

        await SendAsync(answer, "yes");

        using var db = _dbFactory.CreateContext();
        Assert.Equal(0, await db.Products.CountAsync());
    }

    // A price of 0 is a slip (a missing digit or a placeholder), and a Rs.0 product would sell for free: ask for the price instead of showing Save.
    [Theory]
    [InlineData("Kurti - 0")]
    [InlineData("Kurti - 0, stock 5")]
    public async Task APriceOfZero_IsNotPreviewedForSave_ItAsksForThePrice(string line)
    {
        await PreviewAsync("Roman Urdu", line);

        Assert.Equal(MessageTemplates.Get("product.price.zero", "Kurti", "Kurti"), _sent[0]);
        await SendAsync("yes");
        using var db = _dbFactory.CreateContext();
        Assert.Equal(0, await db.Products.CountAsync());
    }

    [Fact]
    public async Task LongBatch_StaysWithinWhatsAppsLimit_AndStillAsksForCost()
    {
        // One line per size: a long preview with no room left for the cost question.
        var sizes = string.Join("/", Enumerable.Range(30, 18));

        await PreviewAsync("Roman Urdu", $"Embroidered Lawn Collection Premium - 3500, size {sizes}");

        Assert.Contains(_sent, m => m.Contains(MessageTemplates.Get("product.cost.ask")));
        Assert.All(_sent.Where(m => m.Contains(MessageTemplates.Get("product.cost.ask"))), m => Assert.True(m.Length <= 1024, $"{m.Length}"));
    }
}

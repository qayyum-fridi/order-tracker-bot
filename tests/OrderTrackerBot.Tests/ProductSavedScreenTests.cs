using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

// The product-saved, bulk-saved and catalog messages.
public class ProductSavedScreenTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly List<string> _sent = new();

    public ProductSavedScreenTests()
    {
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
            var engine = new ConversationEngine(db, Mock.Of<IAiOrderAssistant>(), _sender.Object, Mock.Of<IFounderAlertNotifier>(),
                features: new FeatureOptions { IndustryQuestion = true, OldDataImport = false });
            await engine.HandleIncomingMessageAsync(Phone, message, default);
        }
    }

    private async Task SetUpAsync(string language)
    {
        await SendAsync("hi", language, "1", "Ayesha Collections", "1");
        _sent.Clear();
    }

    [Theory]
    [InlineData("Roman Urdu", "✅ Lawn Suit catalog mein add ho gaya!", "• Price: Rs.3,500", "• Stock: 10", "4 tareeqe", "quantity bhi likhein", "Agla product")]
    [InlineData("English", "✅ Lawn Suit has been added to your catalog!", "• Price: Rs.3,500", "• Stock: 10", "4 ways to add products", "stock quantity", "another product")]
    [InlineData("اردو", "✅ Lawn Suit آپ کے کیٹلاگ میں شامل ہو گیا ہے!", "• قیمت: Rs.3,500", "• اسٹاک: 10", "4 طریقے", "مقدار بھی لکھیں", "اگلی پروڈکٹ")]
    public async Task FirstSave_ShowsPriceAndStockOnTheirOwnLines(string language, params string[] parts)
    {
        await SetUpAsync(language);

        await SendAsync("Lawn Suit - 3500, stock 10");

        var reply = Assert.Single(_sent, m => m.Contains("Lawn Suit"));
        foreach (var part in parts.Concat(new[] { "add product", "catalog" })) Assert.Contains(part, reply);
        Assert.DoesNotContain("(stock", reply);
        Assert.True(reply.Length <= 1024, $"{reply.Length}");
    }

    [Theory]
    [InlineData("Roman Urdu", "✅ 2 products aapke catalog mein save ho gaye hain!", "Agla product")]
    [InlineData("English", "✅ 2 products have been saved to your catalog!", "another product")]
    [InlineData("اردو", "✅ 2 پروڈکٹس آپ کے کیٹلاگ میں محفوظ ہو گئی ہیں!", "اگلی پروڈکٹ")]
    public async Task BulkSave_ReportsTheCountAndHowToContinue(string language, string heading, string next)
    {
        await SetUpAsync(language);

        await SendAsync("Shirt - 1800; Dupatta - 600");

        var reply = Assert.Single(_sent, m => m.Contains("Dupatta"));
        foreach (var part in new[] { heading, next, "1 Shirt - Rs.1,800", "2 Dupatta - Rs.600", "catalog" }) Assert.Contains(part, reply);
    }

    [Fact]
    public async Task Catalog_ShowsTheTipAndHowToAddAndEdit()
    {
        await SetUpAsync("Roman Urdu");
        await SendAsync("Shirt - 1800; Dupatta - 600");
        _sent.Clear();

        await SendAsync("catalog");

        var catalog = Assert.Single(_sent, m => m.Contains("Dupatta"));
        foreach (var part in new[] { "Aapka Product Catalog (2 products)", "category ke mutabiq", "\"add product\"", "edit product:" })
            Assert.Contains(part, catalog);
    }
}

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
    private readonly List<string[]> _buttons = new();
    private bool _confirm;

    public ProductSavedScreenTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, labels, _) => { _sent.Add(body); _buttons.Add(labels.ToArray()); }).Returns(Task.CompletedTask);
    }

    public void Dispose() => _dbFactory.Dispose();

    private async Task SendAsync(params string[] messages)
    {
        foreach (var message in messages)
        {
            using var db = _dbFactory.CreateContext();
            var engine = new ConversationEngine(db, Mock.Of<IAiOrderAssistant>(), _sender.Object, Mock.Of<IFounderAlertNotifier>(),
                features: new FeatureOptions { IndustryQuestion = true, OldDataImport = false, ProductConfirmation = _confirm });
            await engine.HandleIncomingMessageAsync(Phone, message, default);
        }
    }

    private async Task SetUpAsync(string language)
    {
        await SendAsync("hi", language, "1", "Ayesha Collections", "skip", "1");
        _sent.Clear();
    }

    [Theory]
    [InlineData("Roman Urdu", "✅ Lawn Suit catalog mein add ho gaya!\n• Price: Rs.3,500 (cost Rs.2,500)\n• Stock: 20\n\nAgla product likhein ya neeche se option chunein:", "📋 Menu")]
    [InlineData("English", "✅ Lawn Suit has been added to your catalog!\n• Price: Rs.3,500 (cost Rs.2,500)\n• Stock: 20\n\nType the next product or choose an option below:", "📋 Menu")]
    [InlineData("اردو", "✅ Lawn Suit آپ کے کیٹلاگ میں شامل ہو گیا ہے!\n• قیمت: Rs.3,500 (cost Rs.2,500)\n• اسٹاک: 20\n\nاگلی پروڈکٹ لکھیں یا نیچے سے آپشن چنیں:", "📋 مینو")]
    public async Task Save_SendsOneButtonMessage(string language, string body, string menu)
    {
        _confirm = true;
        await SetUpAsync(language);
        await SendAsync("add product", "Lawn Suit - 3500, cost 2500, stock 20");
        _sent.Clear();
        _buttons.Clear();

        await SendAsync("✅ Save");

        Assert.Equal(body, Assert.Single(_sent));
        Assert.Equal(new[] { "🛍️ Add product", "📋 Catalog", menu }, Assert.Single(_buttons));
    }

    // "Agla product likhein" must be true: after that message a plain line, with no dash, is the next product.
    [Fact]
    public async Task AfterSave_APlainLineIsTheNextProduct()
    {
        _confirm = true;
        await SetUpAsync("Roman Urdu");
        await SendAsync("add product", "Lawn Suit - 3500", "✅ Save");
        _sent.Clear();

        await SendAsync("Khaddar Shawl 1800");

        Assert.Contains("Khaddar Shawl", Assert.Single(_sent));
        Assert.Equal(new[] { "✅ Save", "❌ Cancel" }, _buttons[^1]);
    }

    [Theory]
    [InlineData("🛍️ Add product", "tapflow.product.next")]
    [InlineData("📋 Catalog", "commands.017")]
    public async Task SavedButtons_RunTheirCommand(string label, string key)
    {
        _confirm = true;
        await SetUpAsync("Roman Urdu");
        await SendAsync("add product", "Lawn Suit - 3500", "✅ Save");
        _sent.Clear();

        await SendAsync(label);

        var expected = key == "tapflow.product.next" ? OrderTrackerBot.Application.Templates.MessageTemplates.Get(key) : "Aapka Product Catalog";
        Assert.Contains(_sent, m => m.Contains(expected, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("Roman Urdu", "✅ 2 products aapke catalog mein save ho gaye hain!", "Agla product")]
    [InlineData("English", "✅ 2 products have been saved to your catalog!", "another product")]
    [InlineData("اردو", "✅ 2 پروڈکٹس آپ کے کیٹلاگ میں محفوظ ہو گئی ہیں!", "اگلی پروڈکٹ")]
    public async Task BulkSave_ReportsTheCountAndHowToContinue(string language, string heading, string next)
    {
        await SetUpAsync(language);

        await SendAsync("Shirt - 1800; Stole - 600");

        var reply = Assert.Single(_sent, m => m.Contains("Stole"));
        foreach (var part in new[] { heading, next, "1 Shirt - Rs.1,800", "2 Stole - Rs.600", "catalog" }) Assert.Contains(part, reply);
    }

    [Fact]
    public async Task Catalog_ShowsTheTipAndHowToAddAndEdit()
    {
        await SetUpAsync("Roman Urdu");
        await SendAsync("Shirt - 1800; Stole - 600");
        _sent.Clear();

        await SendAsync("catalog");

        var catalog = Assert.Single(_sent, m => m.Contains("Stole"));
        foreach (var part in new[] { "Aapka Product Catalog (2 products)", "category ke mutabiq", "\"add product\"", "edit product:" })
            Assert.Contains(part, catalog);
    }
}

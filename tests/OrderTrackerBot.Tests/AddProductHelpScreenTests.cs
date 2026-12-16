using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using Xunit;

namespace OrderTrackerBot.Tests;

// The "add product" instructions: every typed example must really be a product line.
public class AddProductHelpScreenTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly List<string> _sent = new();

    public AddProductHelpScreenTests()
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
                features: new FeatureOptions { IndustryQuestion = true, OldDataImport = false, MvpOnly = true });
            await engine.HandleIncomingMessageAsync(Phone, message, default);
        }
    }

    [Theory]
    [InlineData("Roman Urdu", "Product add karne ke tareeqe", "Photo ya screenshot", "Voice note", "Ab product ki details likhein")]
    [InlineData("English", "Ways to add products", "Photo or screenshot", "Voice note", "Now type your product details")]
    [InlineData("اردو", "پروڈکٹس شامل کرنے کے طریقے", "تصویر یا اسکرین شاٹ", "وائس نوٹ", "اب پروڈکٹ کی تفصیلات لکھیں")]
    public async Task AddProduct_ListsEveryWay_InTheSellersLanguage(string language, string heading, string photo, string voice, string next)
    {
        await SendAsync("hi", language, "1", "Ayesha Collections", "skip", "1");
        _sent.Clear();

        await SendAsync("add product");

        var help = string.Join("\n", _sent);
        foreach (var part in new[] { heading, photo, voice, next, "YES", "size S/M/L", "unit: " })
            Assert.Contains(part, help);
        Assert.All(_sent, m => Assert.True(m.Length <= 4096, $"{m.Length}"));
    }

    [Fact]
    public void EveryTypedExample_IsAProductLine()
    {
        var examples = MessageTemplates.Get("product.formats", ConversationEngine.ProductFormatArgs(IndustryProfiles.General)).Split('\n')
            .Where(l => l.Contains(" - ") || l.Contains(" = ")).ToList();

        Assert.True(examples.Count >= 6, string.Join(" | ", examples));
        Assert.All(examples, line => Assert.True(CommandParser.TryParseProductLine(line, out ProductLine? _), line));
    }
}

public class IndustryExampleTests
{
    [Fact]
    public void EveryShopKind_GetsItsOwnExamples_NeverClothingWordsOutsideClothing()
    {
        foreach (var shop in IndustryProfiles.All.Append(IndustryProfiles.General))
        {
            var text = string.Join("\n",
                MessageTemplates.Get("product.formats", ConversationEngine.ProductFormatArgs(shop)),
                MessageTemplates.Get("entry-help.001", shop.SimpleProduct, shop.SimpleProductName),
                MessageTemplates.Get("howto.addentry", shop.FullProduct, shop.MainName),
                MessageTemplates.Get("tapflow.cart.failed", "x", shop.SimpleProductName + " 2"));
            Assert.Contains(shop.SimpleProduct, text);
            if (shop.Key != "clothing")
                foreach (var word in new[] { "Dupatta", "Kurti", "Kurta", "Frock", "Stole", "Lawn" })
                    Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
        }
        Assert.DoesNotContain(IndustryProfiles.General.ProductLines, l => l.Contains("Lawn") || l.Contains("Dupatta") || l.Contains("Kurti"));
    }

    [Fact]
    public void NoGenericTemplate_HardcodesAClothingExample()
    {
        var words = new[] { "Dupatta", "Kurti", "Kurta", "Frock", "Stole", "Lawn" };
        var hits = MessageTemplates.All.Where(t => words.Any(w => t.Value.Contains(w, StringComparison.OrdinalIgnoreCase))).Select(t => t.Key).ToList();
        Assert.True(hits.Count == 0, "Examples come from the shop profile (IndustryProfiles), not the template: " + string.Join(", ", hits));
    }

    [Fact]
    public void TheGuide_ShowsATextAndAVoiceExample_ForEachShopKind()
    {
        foreach (var shop in IndustryProfiles.All.Append(IndustryProfiles.General))
        {
            var order = MessageTemplates.Get("guide.004", shop.OrderExample, shop.SpokenOrder);
            var product = MessageTemplates.Get("guide.007", shop.SimpleProduct, shop.SpokenProduct);
            Assert.Contains(shop.OrderExample, order);
            Assert.Contains("voice", order, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(shop.SpokenProduct, product);
            Assert.DoesNotContain("{", order + product);
        }
    }

    [Fact]
    public void NoTemplate_OpensWithAnApology()
    {
        var hits = MessageTemplates.All.Where(t => t.Value.Contains("Maaf kijiye", StringComparison.OrdinalIgnoreCase)).Select(t => t.Key).ToList();
        Assert.True(hits.Count == 0, "Say what happened and what to type next, without an apology opener: " + string.Join(", ", hits));
    }
}

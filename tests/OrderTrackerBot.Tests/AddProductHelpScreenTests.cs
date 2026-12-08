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
    [InlineData("Roman Urdu", "Product add karne ke tareeqe", "Photo ya screenshot", "Voice note", "File upload", "Ab product ki details likhein")]
    [InlineData("English", "Ways to add products", "Photo or screenshot", "Voice note", "File upload", "Now type your product details")]
    [InlineData("اردو", "پروڈکٹس شامل کرنے کے طریقے", "تصویر یا اسکرین شاٹ", "وائس نوٹ", "فائل اپ لوڈ", "اب پروڈکٹ کی تفصیلات لکھیں")]
    public async Task AddProduct_ListsEveryWay_InTheSellersLanguage(string language, string heading, string photo, string voice, string file, string next)
    {
        await SendAsync("hi", language, "1", "Ayesha Collections", "1");
        _sent.Clear();

        await SendAsync("add product");

        var help = string.Join("\n", _sent);
        foreach (var part in new[] { heading, photo, voice, file, next, "Excel", "TSV", "TXT", "YES", "size S/M/L", "unit: thaan" })
            Assert.Contains(part, help);
        Assert.All(_sent, m => Assert.True(m.Length <= 4096, $"{m.Length}"));
    }

    [Fact]
    public void EveryTypedExample_IsAProductLine()
    {
        var examples = MessageTemplates.Get("product.formats", "Lawn Suit - 3500").Split('\n')
            .Where(l => l.Contains(" - ") || l.Contains(" = ")).ToList();

        Assert.True(examples.Count >= 7, string.Join(" | ", examples));
        Assert.All(examples, line => Assert.True(CommandParser.TryParseProductLine(line, out ProductLine? _), line));
    }
}

using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

// The setup-complete screen and the "shop only or delivery too" question, in all three languages.
public class SetupCompleteScreenTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly List<(string Body, string Button, IReadOnlyList<MenuSection> Sections)> _lists = new();
    private readonly List<(string Body, IReadOnlyList<string> Labels)> _buttons = new();

    public SetupCompleteScreenTests()
    {
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, button, sections, _) => _lists.Add((body, button, sections)))
            .Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, labels, _) => _buttons.Add((body, labels)))
            .Returns(Task.CompletedTask);
    }

    public void Dispose() => _dbFactory.Dispose();

    private Task SendAsync(params string[] messages) => SendAsync(true, messages);

    private async Task SendAsync(bool industryQuestion, params string[] messages)
    {
        foreach (var message in messages)
        {
            using var db = _dbFactory.CreateContext();
            var engine = new ConversationEngine(db, Mock.Of<IAiOrderAssistant>(), _sender.Object, Mock.Of<IFounderAlertNotifier>(),
                new BillingOptions(), features: new FeatureOptions { IndustryQuestion = industryQuestion, OldDataImport = false, Payments = true });
            await engine.HandleIncomingMessageAsync(Phone, message, default);
        }
    }

    private Task CompleteSetupAsync(string language) => SendAsync("hi", language, "1", "Ayesha Collections", "skip", "1");

    private async Task<string?> SalesModeAsync()
    {
        using var db = _dbFactory.CreateContext();
        return (await db.Sellers.SingleAsync()).SalesMode;
    }

    [Theory]
    [InlineData("Roman Urdu", "Aapka setup mukammal ho gaya hai", "Kapray / Lawn / Boutique", "14 din ka FREE trial", "Zaroori hidayat", "➕ Pehla product add", "Aap apni products kaise bechte hain?")]
    [InlineData("English", "Your setup is complete", "Clothing / Boutique", "14-day FREE trial", "Important notice", "➕ Add First Product", "How do you sell your products?")]
    [InlineData("اردو", "آپ کا سیٹ اپ مکمل ہو گیا ہے", "کپڑے", "14 دن کا مفت ٹرائل", "اہم ہدایت", "➕ پہلی پروڈکٹ شامل کریں", "آپ اپنی مصنوعات کیسے فروخت کرتے ہیں؟")]
    public async Task Screen_IsWrittenInTheSellersLanguage_AndFitsWhatsApp(
        string language, string done, string shop, string trial, string notice, string firstRow, string question)
    {
        await CompleteSetupAsync(language);

        // The selling-mode question is the last step: it comes first, and the completion screen only after its answer.
        var ask = _buttons[^1];
        Assert.Contains(question, ask.Body);
        Assert.Equal(2, ask.Labels.Count);
        Assert.All(ask.Labels, l => Assert.True(l.Length <= 20, l));
        Assert.DoesNotContain(_lists, l => l.Body.Contains(done));

        await SendAsync(ask.Labels[0]);

        var screen = _lists[^1];
        foreach (var part in new[] { done, shop, trial, notice, firstRow, "YES / Save" })
            Assert.Contains(part, screen.Body);
        Assert.True(screen.Body.Length <= 1024, $"{screen.Body.Length}");
        Assert.True(screen.Button.Length <= 20, screen.Button);

        var rows = screen.Sections.SelectMany(s => s.Rows).ToList();
        Assert.Equal(new[] { "add product", "new order", "guide", "catalog", "add payment", "menu", "help" }, rows.Select(r => r.Id));
        Assert.Equal(firstRow, rows[0].Title);
        Assert.All(rows, r => Assert.True(r.Title.Length <= 24, r.Title));
        Assert.All(screen.Sections, s => Assert.True(s.Title.Length <= 24, s.Title));
        if (language != "Roman Urdu")
        {
            Assert.DoesNotContain("Pehla", screen.Body + string.Join(" ", rows.Select(r => r.Title)));
            Assert.DoesNotContain("Aapka", screen.Body);
        }
        // The text names the button that is really shown, then the row inside it.
        Assert.Contains($"\"{screen.Button}\"", screen.Body);
        Assert.Contains($"\"{firstRow}\"", screen.Body);
    }

    [Fact]
    public async Task QuestionIgnored_TheCompletionScreenIsStillSent_Once()
    {
        await CompleteSetupAsync("Roman Urdu");

        await SendAsync("menu");
        Assert.Single(_lists, l => l.Body.Contains("Aapka setup mukammal ho gaya hai"));

        await SendAsync("Sirf dukaan par");
        await SendAsync("menu");
        Assert.Single(_lists, l => l.Body.Contains("Aapka setup mukammal ho gaya hai"));
    }

    [Fact]
    public async Task ACommandThatEndsSetup_CompletesAtOnce_WithoutTheQuestion()
    {
        await SendAsync(false, "hi", "Roman Urdu", "1", "Ayesha Collections", "skip", "Frock - 1800", "mark 1 shipped");

        Assert.Single(_lists, l => l.Body.Contains("Aapka setup mukammal ho gaya hai"));
        Assert.DoesNotContain(_buttons, b => b.Body.Contains("Aap apni products kaise bechte hain?"));
    }

    [Theory]
    [InlineData("Roman Urdu")]
    [InlineData("English")]
    [InlineData("اردو")]
    public async Task EachShownButton_SavesItsOwnMode(string language)
    {
        await CompleteSetupAsync(language);

        await SendAsync(_buttons[^1].Labels[1]);

        Assert.Equal("delivery", await SalesModeAsync());
    }

    [Theory]
    [InlineData("Sirf dukaan par", "counter")]
    [InlineData("In-store only", "counter")]
    [InlineData("صرف دکان پر", "counter")]
    [InlineData("Delivery bhi hai", "delivery")]
    [InlineData("DELIVERY BHI HAI", "delivery")]
    [InlineData("Dukaan par bhi aur delivery bhi", "delivery")]
    [InlineData("Dukan par bhi aur delivery bhi", "delivery")]
    [InlineData("In-store and delivery", "delivery")]
    [InlineData("دکان پر بھی اور ڈیلیوری بھی", "delivery")]
    public async Task TypedAnswer_SavesTheMode(string answer, string expected)
    {
        await CompleteSetupAsync("Roman Urdu");

        await SendAsync(answer);

        Assert.Equal(expected, await SalesModeAsync());
    }

    [Fact]
    public async Task WrongNumber_AsksAgain_ThenTakesTheAnswer()
    {
        await CompleteSetupAsync("Roman Urdu");
        var asked = _buttons.Count;

        await SendAsync("3");

        Assert.Null(await SalesModeAsync());
        Assert.Equal(asked + 1, _buttons.Count);

        await SendAsync("2");
        Assert.Equal("delivery", await SalesModeAsync());
    }
}

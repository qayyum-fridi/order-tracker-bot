using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// "Baad mein karein" at the shop-name question leaves setup, and a greeting there is answered as a greeting.
public class OnboardingDeferTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly List<string> _sent = new();

    public OnboardingDeferTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
    }

    public void Dispose() => _dbFactory.Dispose();

    /// <summary>Sends the messages in order; _sent then holds the replies to the last one.</summary>
    private async Task SendAsync(params string[] messages)
    {
        foreach (var message in messages)
        {
            _sent.Clear();
            using var db = _dbFactory.CreateContext();
            var engine = new ConversationEngine(db, Mock.Of<IAiOrderAssistant>(), _sender.Object, Mock.Of<IFounderAlertNotifier>(),
                features: new FeatureOptions { ShortcutButtons = false, OldDataImport = false });
            await engine.HandleIncomingMessageAsync(Phone, message, default);
        }
    }

    private async Task AssertSellerAsync(ConversationState state, bool onboarded, string? name)
    {
        using var db = _dbFactory.CreateContext();
        var seller = await db.Sellers.Include(s => s.Session).SingleAsync();
        Assert.Equal(state, seller.Session!.State);
        Assert.Equal(onboarded, seller.OnboardingComplete);
        Assert.Equal(name, seller.BusinessName);
    }

    [Theory]
    [InlineData("Baad mein karein")]
    [InlineData("Set Up Later")]
    [InlineData("بعد میں کروں گا")]
    [InlineData("skip")]
    public async Task Later_LeavesSetup_WithoutAName(string tapped)
    {
        await SendAsync("hi", "Roman Urdu", "Setup shuru karein", tapped);

        await AssertSellerAsync(ConversationState.Idle, onboarded: true, name: null);
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("help")]
    [InlineData("orders today")]
    public async Task AfterLater_MessagesAreNotReadAsTheShopName(string next)
    {
        await SendAsync("hi", "Roman Urdu", "Setup shuru karein", "Baad mein karein", next);

        await AssertSellerAsync(ConversationState.Idle, onboarded: true, name: null);
        Assert.DoesNotContain(MessageTemplates.Get("business.name.invalid", next), _sent);
        Assert.DoesNotContain(MessageTemplates.Get("business.name.ask"), _sent);
    }

    [Theory]
    [InlineData("dukaan ka naam: Ali Clothing", "Ali Clothing")]
    [InlineData("shop name: Ali Clothing", "Ali Clothing")]
    [InlineData("دکان کا نام: علی کلاتھنگ", "علی کلاتھنگ")]
    public async Task AfterLater_TheNameCanStillBeAdded(string typed, string expected)
    {
        await SendAsync("hi", "Roman Urdu", "Setup shuru karein", "Baad mein karein", typed);

        await AssertSellerAsync(ConversationState.Idle, onboarded: true, name: expected);
        Assert.Contains(MessageTemplates.Get("business.name.saved", expected), _sent);
    }

    [Theory]
    [InlineData("hello", "business.name.greeting")]
    [InlineData("Hi!", "business.name.greeting")]
    [InlineData("hello ji", "business.name.greeting")]
    [InlineData("assalam o alaikum", "business.name.greeting.salam")]
    [InlineData("Assalam-o-Alaikum", "business.name.greeting.salam")]
    [InlineData("assalamualaikum", "business.name.greeting.salam")]
    [InlineData("salam", "business.name.greeting.salam")]
    [InlineData("AoA", "business.name.greeting.salam")]
    [InlineData("السلام علیکم", "business.name.greeting.salam")]
    public async Task GreetingAtTheNameQuestion_IsGreetedBack(string typed, string key)
    {
        await SendAsync("hi", "Roman Urdu", "Setup shuru karein", typed);

        await AssertSellerAsync(ConversationState.OnboardingBusinessName, onboarded: false, name: null);
        Assert.Equal(new[] { MessageTemplates.Get(key) }, _sent);
    }

    [Theory]
    [InlineData("Salam Traders")]
    [InlineData("Hello Kitty Store")]
    public async Task NameThatStartsWithAGreetingWord_IsStillSaved(string typed)
    {
        await SendAsync("hi", "Roman Urdu", "Setup shuru karein", typed);

        using var db = _dbFactory.CreateContext();
        Assert.Equal(typed, (await db.Sellers.SingleAsync()).BusinessName);
    }

    [Theory]
    [InlineData("assalam o alaikum")]
    [InlineData("hello ji")]
    public async Task GreetingAtTheStartChoice_IsNotOfferedAsTheName(string typed)
    {
        await SendAsync("hi", "Roman Urdu", typed);

        await AssertSellerAsync(ConversationState.OnboardingStartChoice, onboarded: false, name: null);
        Assert.Equal(new[] { MessageTemplates.Get("guidance.004") }, _sent);
    }
}

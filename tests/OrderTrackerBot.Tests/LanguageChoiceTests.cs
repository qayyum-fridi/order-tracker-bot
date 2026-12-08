using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// The first screen takes a language only when one is clearly named; anything else repeats the question.
public class LanguageChoiceTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly List<(string Body, IReadOnlyList<string> Buttons)> _buttons = new();

    public LanguageChoiceTests() =>
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, b, _) => _buttons.Add((body, b))).Returns(Task.CompletedTask);

    public void Dispose() => _dbFactory.Dispose();

    private async Task SendAsync(params string[] messages)
    {
        foreach (var message in messages)
        {
            using var db = _dbFactory.CreateContext();
            var engine = new ConversationEngine(db, Mock.Of<IAiOrderAssistant>(), _sender.Object, Mock.Of<IFounderAlertNotifier>(),
                features: new FeatureOptions { ShortcutButtons = false, OldDataImport = false });
            await engine.HandleIncomingMessageAsync(Phone, message, default);
        }
    }

    [Theory]
    [InlineData("hi")]
    [InlineData("Punjabi")]
    [InlineData("123")]
    [InlineData("👋")]
    [InlineData("menu")]
    [InlineData("Eng")]
    [InlineData("Urdu / English")]
    [InlineData("not english")]
    public async Task AnythingElse_RepeatsTheLanguageQuestion(string typed)
    {
        await SendAsync("hi", typed);

        using var db = _dbFactory.CreateContext();
        Assert.Equal(ConversationState.OnboardingLanguage, (await db.Sessions.SingleAsync()).State);
        Assert.Equal(MessageTemplates.Get("onboarding.031"), _buttons[^1].Body);
        Assert.Equal(Lang.ButtonLabels, _buttons[^1].Buttons);
    }

    [Theory]
    [InlineData("Roman Urdu", Lang.RomanUrdu)]
    [InlineData("roman", Lang.RomanUrdu)]
    [InlineData("1", Lang.RomanUrdu)]
    [InlineData("ENGLISH", Lang.English)]
    [InlineData("English please", Lang.English)]
    [InlineData("2", Lang.English)]
    [InlineData("اردو", Lang.UrduScript)]
    [InlineData("اردو زبان", Lang.UrduScript)]
    [InlineData("Urdu", Lang.UrduScript)]
    [InlineData("3", Lang.UrduScript)]
    public async Task ClearAnswer_PicksThatLanguage(string typed, string expected)
    {
        await SendAsync("hi", typed);

        using var db = _dbFactory.CreateContext();
        Assert.Equal(expected, (await db.Sellers.SingleAsync()).PreferredLanguage);
        Assert.Equal(ConversationState.OnboardingStartChoice, (await db.Sessions.SingleAsync()).State);
    }

    [Theory]
    [InlineData("English")]
    [InlineData("Roman Urdu")]
    [InlineData("اردو")]
    public async Task OldLanguageButtonAtTheShopNameQuestion_IsNotTheName(string tapped)
    {
        await SendAsync("hi", "Roman Urdu", "Setup shuru karein", tapped);

        using var db = _dbFactory.CreateContext();
        Assert.Null((await db.Sellers.SingleAsync()).BusinessName);
        Assert.Equal(ConversationState.OnboardingBusinessName, (await db.Sessions.SingleAsync()).State);
    }

    [Fact]
    public async Task RepeatedLanguageTap_KeepsTheHiddenImportButtonHidden()
    {
        await SendAsync("hi", "Roman Urdu", "Roman Urdu");

        Assert.DoesNotContain(_buttons[^1].Buttons, b => b.Contains("Purana"));
    }
}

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

    // The Urdu-script confirmation itself calls English "انگریزی", so a seller who answers with that word must be understood.
    [Theory]
    [InlineData("انگریزی")]
    [InlineData("انگریزی زبان")]
    public async Task UrduWordForEnglish_PicksEnglish(string typed)
    {
        await SendAsync("hi", typed);

        using var db = _dbFactory.CreateContext();
        Assert.Equal(Lang.English, (await db.Sellers.SingleAsync()).PreferredLanguage);
    }

    // Only two start buttons are shown when old-data import is off: "3" is neither a choice nor a shop name, so the choices come back.
    [Theory]
    [InlineData("3")]
    [InlineData("0")]
    [InlineData("12")]
    public async Task NumberWithNoStartButton_ShowsTheStartChoiceAgain(string typed)
    {
        await SendAsync("hi", "Roman Urdu", typed);

        using var db = _dbFactory.CreateContext();
        Assert.Equal(ConversationState.OnboardingStartChoice, (await db.Sessions.SingleAsync()).State);
        Assert.Equal(2, _buttons[^1].Buttons.Count);
        Assert.Equal(MessageTemplates.Get("guidance.004"), _buttons[^1].Body);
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

    // A tap can arrive after a restart, so the English and Urdu button wording must be recognised without the translator's memory.
    [Theory]
    [InlineData("Start Setup", false)]
    [InlineData("سیٹ اپ شروع کریں", false)]
    [InlineData("View Guide", true)]
    [InlineData("پہلے رہنمائی دیکھیں", true)]
    public async Task TranslatedStartButton_OpensSetup_AndIsNotTheShopName(string typed, bool guide)
    {
        await SendAsync("hi", "Roman Urdu", typed);

        using var db = _dbFactory.CreateContext();
        Assert.Null((await db.Sellers.SingleAsync()).BusinessName);
        Assert.Equal(ConversationState.OnboardingBusinessName, (await db.Sessions.SingleAsync()).State);
        // The guide button is left out of the name question once the guide has been sent.
        Assert.Equal(guide, !_buttons[^1].Buttons.Any(b => b.Contains("Guide")));

        await SendAsync(typed);
        using var after = _dbFactory.CreateContext();
        Assert.Null((await after.Sellers.SingleAsync()).BusinessName);
    }

    [Theory]
    [InlineData("xyz")]
    [InlineData("Punjabi")]
    [InlineData("change")]
    [InlineData("kya?")]
    [InlineData("yeh kya hai?")]
    [InlineData("یہ کیا ہے؟")]
    [InlineData("menu")]
    [InlineData("hi")]
    public async Task StrayTextAtTheStartChoice_ShowsTheChoicesAgain_AndStartsNothing(string typed)
    {
        await SendAsync("hi", "Roman Urdu", typed);

        using var db = _dbFactory.CreateContext();
        Assert.Null((await db.Sellers.SingleAsync()).BusinessName);
        Assert.Equal(ConversationState.OnboardingStartChoice, (await db.Sessions.SingleAsync()).State);
        Assert.Equal(MessageTemplates.Get("guidance.004"), _buttons[^1].Body);
    }

    [Theory]
    [InlineData("Setup karo")]
    [InlineData("haan")]
    [InlineData("ok")]
    public async Task SetupAnswerAtTheStartChoice_StillOpensTheShopNameQuestion(string typed)
    {
        await SendAsync("hi", "Roman Urdu", typed);

        using var db = _dbFactory.CreateContext();
        Assert.Equal(ConversationState.OnboardingBusinessName, (await db.Sessions.SingleAsync()).State);
    }

    [Fact]
    public async Task ShopNameSentenceAtTheStartChoice_IsConfirmedBeforeItIsSaved()
    {
        await SendAsync("hi", "Roman Urdu", "Ali Clothing");

        using (var db = _dbFactory.CreateContext())
        {
            Assert.Null((await db.Sellers.SingleAsync()).BusinessName);
            Assert.Equal(ConversationState.OnboardingStartChoice, (await db.Sessions.SingleAsync()).State);
        }
        Assert.Equal(MessageTemplates.Get("business.name.confirm", "Ali Clothing"), _buttons[^1].Body);

        await SendAsync("Haan");
        using var after = _dbFactory.CreateContext();
        Assert.Equal("Ali Clothing", (await after.Sellers.SingleAsync()).BusinessName);
    }

    // A question typed without a "?" can look like a name: it is asked about, never saved or started as setup.
    [Fact]
    public async Task QuestionWithoutAMark_IsAskedAbout_NotSavedAsTheName()
    {
        await SendAsync("hi", "Roman Urdu", "kal order kitne aaye");

        using var db = _dbFactory.CreateContext();
        Assert.Null((await db.Sellers.SingleAsync()).BusinessName);
        Assert.Equal(ConversationState.OnboardingStartChoice, (await db.Sessions.SingleAsync()).State);
        Assert.Equal(MessageTemplates.Get("business.name.confirm", "kal order kitne aaye"), _buttons[^1].Body);
    }

    [Fact]
    public async Task ShopNameRefused_AsksForTheNameAgain_AndSavesNothing()
    {
        await SendAsync("hi", "Roman Urdu", "Ali Clothing", "Nahi");

        using var db = _dbFactory.CreateContext();
        Assert.Null((await db.Sellers.SingleAsync()).BusinessName);
        Assert.Equal(ConversationState.OnboardingBusinessName, (await db.Sessions.SingleAsync()).State);
    }

    [Fact]
    public async Task ShopNameOffered_ThenAChoiceTap_DropsTheOfferAndFollowsTheTap()
    {
        await SendAsync("hi", "Roman Urdu", "Ali Clothing", "Pehle guide dekhein", "Haan");

        using var db = _dbFactory.CreateContext();
        // The guide ran, and the later "Haan" answers the shop-name question: it is not the offered name.
        Assert.NotEqual("Ali Clothing", (await db.Sellers.SingleAsync()).BusinessName);
        Assert.Equal(ConversationState.OnboardingBusinessName, (await db.Sessions.SingleAsync()).State);
    }

    // New, translated and earlier labels of the shop-name buttons: none of them is a shop name.
    [Theory]
    [InlineData("📖 Guide dekhein", ConversationState.OnboardingBusinessName)]
    [InlineData("View Guide", ConversationState.OnboardingBusinessName)]
    [InlineData("رہنمائی دیکھیں", ConversationState.OnboardingBusinessName)]
    [InlineData("Zaban tabdeel karein", ConversationState.OnboardingLanguage)]
    [InlineData("Change Language", ConversationState.OnboardingLanguage)]
    [InlineData("زبان تبدیل کریں", ConversationState.OnboardingLanguage)]
    [InlineData("Language badlein", ConversationState.OnboardingLanguage)]
    [InlineData("Baad mein karein", ConversationState.OnboardingBusinessName)]
    [InlineData("Set Up Later", ConversationState.OnboardingBusinessName)]
    [InlineData("بعد میں کروں گا", ConversationState.OnboardingBusinessName)]
    [InlineData("Baad mein karunga", ConversationState.OnboardingBusinessName)]
    public async Task ShopNameButton_DoesItsAction_AndIsNotTheShopName(string tapped, ConversationState expected)
    {
        await SendAsync("hi", "Roman Urdu", "Setup shuru karein", tapped);

        using var db = _dbFactory.CreateContext();
        Assert.Null((await db.Sellers.SingleAsync()).BusinessName);
        Assert.Equal(expected, (await db.Sessions.SingleAsync()).State);
    }

    [Theory]
    [InlineData("kya?")]
    [InlineData("menu")]
    [InlineData("help")]
    [InlineData("ok")]
    [InlineData("haan")]
    [InlineData("Hello")]
    [InlineData("skip")]
    [InlineData("orders today")]
    public async Task ChatOrCommandAtTheShopNameQuestion_IsNotSaved(string typed)
    {
        await SendAsync("hi", "Roman Urdu", "Setup shuru karein", typed);

        using var db = _dbFactory.CreateContext();
        Assert.Null((await db.Sellers.SingleAsync()).BusinessName);
        Assert.Equal(ConversationState.OnboardingBusinessName, (await db.Sessions.SingleAsync()).State);
    }

    [Theory]
    [InlineData("Almadina")]
    [InlineData("Shop 786")]
    [InlineData("علی کلاتھنگ")]
    public async Task RealName_IsStillSaved(string typed)
    {
        await SendAsync("hi", "Roman Urdu", "Setup shuru karein", typed);

        using var db = _dbFactory.CreateContext();
        Assert.Equal(typed, (await db.Sellers.SingleAsync()).BusinessName);
    }

    [Fact]
    public async Task LanguageChangedAtTheShopNameQuestion_AsksTheNameAgain_OnlyThatOnce()
    {
        await SendAsync("hi", "Roman Urdu", "Setup shuru karein", "Zaban tabdeel karein", "English");

        using (var db = _dbFactory.CreateContext())
        {
            Assert.Equal(Lang.English, (await db.Sellers.SingleAsync()).PreferredLanguage);
            Assert.Equal(ConversationState.OnboardingBusinessName, (await db.Sessions.SingleAsync()).State);
        }
        Assert.True(MessageTranslations.TryTranslate(MessageTemplates.Get("business.name.ask"), Lang.English, out var ask));
        Assert.Equal(ask, _buttons[^1].Body);

        await SendAsync("Ali Clothing");
        using var after = _dbFactory.CreateContext();
        Assert.Equal("Ali Clothing", (await after.Sellers.SingleAsync()).BusinessName);
    }

    // WhatsApp folds a long message behind "Read more", so the onboarding guide is one short message. Both ways into it are covered.
    [Theory]
    [InlineData("Roman Urdu", "Pehle guide dekhein", "Mukhtasar guide")]
    [InlineData("Roman Urdu", "Setup shuru karein|Guide dekhein", "Mukhtasar guide")]
    [InlineData("English", "Pehle guide dekhein", "Quick guide")]
    [InlineData("English", "Setup shuru karein|Guide dekhein", "Quick guide")]
    [InlineData("اردو", "Pehle guide dekhein", "مختصر گائیڈ")]
    [InlineData("اردو", "Setup shuru karein|Guide dekhein", "مختصر گائیڈ")]
    public async Task OnboardingGuide_IsOneShortMessage_InTheSellersLanguage(string language, string taps, string heading)
    {
        var steps = taps.Split('|');
        await SendAsync(steps[..^1].Prepend(language).Prepend("hi").ToArray());
        _sender.Invocations.Clear();

        await SendAsync(steps[^1]);

        var guide = (string)Assert.Single(_sender.Invocations, i => i.Method.Name == nameof(IWhatsAppSender.SendTextMessageAsync)).Arguments[1];
        Assert.Contains(heading, guide);
        Assert.True(guide.Length < 600, $"guide is {guide.Length} chars");
        Assert.Equal(2, _buttons[^1].Buttons.Count);
    }

    // The sender falls back to plain text when Meta refuses the buttons, so the question must not point at them.
    [Theory]
    [InlineData(Lang.RomanUrdu, "neeche")]
    [InlineData(Lang.English, "below")]
    [InlineData(Lang.UrduScript, "نیچے")]
    public void ShopNameQuestion_DoesNotPromiseButtons(string language, string promise)
    {
        var ask = MessageTemplates.Get("business.name.ask");
        if (language != Lang.RomanUrdu) Assert.True(MessageTranslations.TryTranslate(ask, language, out ask));

        Assert.DoesNotContain(promise, ask, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RepeatedLanguageTap_KeepsTheHiddenImportButtonHidden()
    {
        await SendAsync("hi", "Roman Urdu", "Roman Urdu");

        Assert.DoesNotContain(_buttons[^1].Buttons, b => b.Contains("Purana"));
    }
}

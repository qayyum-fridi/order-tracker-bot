using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Templates;
using Xunit;

namespace OrderTrackerBot.Tests;

// The kind-of-shop list at setup, as an English or Urdu seller sees it.
public class IndustryListTranslationTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly List<(string Body, IReadOnlyList<MenuSection> Sections)> _lists = new();

    public IndustryListTranslationTests() =>
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, sections, _) => _lists.Add((body, sections)))
            .Returns(Task.CompletedTask);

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

    [Theory]
    [InlineData("Hello")]
    [InlineData("hi")]
    [InlineData("salam")]
    public async Task Greeting_JustShowsTheQuestionAgain(string greeting)
    {
        await SendAsync("hi", "Roman Urdu", "1", "Ayesha Collections", "skip", greeting);

        Assert.StartsWith(MessageTemplates.Get("industry.002"), _lists[^1].Body);
        _sender.Verify(s => s.SendTextMessageAsync(Phone, MessageTemplates.Get("onboarding.036"), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("English", Lang.English)]
    [InlineData("اردو", Lang.UrduScript)]
    public async Task LongShopNames_AreCutOnTheRow_NotLeftInRomanUrdu(string picked, string language)
    {
        await SendAsync("hi", picked, "1", "Ayesha Collections", "skip");

        var rows = _lists[^1].Sections.SelectMany(s => s.Rows).ToList();
        foreach (var profile in IndustryProfiles.All)
        {
            Assert.True(MessageTranslations.TryTranslate(profile.Title, language, out var full));
            var row = rows.Single(r => r.Id == $"industry {profile.Key}").Title;
            Assert.True(row.Length <= 24, row);
            Assert.StartsWith(row.TrimEnd('…'), full);
        }
    }

    [Fact]
    public async Task MenuBeforeChoosing_NamesNoShopType()
    {
        await SendAsync("hi", "Roman Urdu", "1", "Ayesha Collections", "skip", "menu");

        var menu = _sender.Invocations.SelectMany(i => i.Arguments.OfType<string>()).Single(a => a.Contains("Main Menu"));
        Assert.Contains(MessageTemplates.Get("menu.shop.unset"), menu);
        Assert.DoesNotContain(IndustryProfiles.General.Title, menu);
    }

    [Theory]
    [InlineData("English", Lang.English, "General Shop")]
    [InlineData("اردو", Lang.UrduScript, "جنرل دکان")]
    public async Task QuestionAndList_AreHandWritten_AndTheShownNameIsAccepted(string picked, string language, string general)
    {
        await SendAsync("hi", picked, "1", "Ayesha Collections", "skip");

        Assert.True(MessageTranslations.TryTranslate(MessageTemplates.Get("industry.002"), language, out var question));
        // The categories are only in the tap list, not repeated in the message body.
        Assert.Equal(question, _lists[^1].Body);
        Assert.Contains(_lists[^1].Sections.SelectMany(s => s.Rows), r => r.Id == "industry general" && r.Title == general);

        await SendAsync(general);
        using var db = _dbFactory.CreateContext();
        Assert.Equal(IndustryProfiles.General.Title, (await db.Sellers.SingleAsync()).BusinessType);
    }
}

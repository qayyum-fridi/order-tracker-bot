using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

public class MvpSmallReplyTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly AppDbContext _db;
    private readonly List<string> _sent = new();
    private readonly List<string> _titles = new();
    private readonly Mock<IWhatsAppSender> _sender = new();

    public MvpSmallReplyTests()
    {
        _db = _dbFactory.CreateContext();
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, t, b, _) =>
            {
                _sent.Add(t);
                foreach (var title in b) Assert.InRange(title.Length, 1, 20);
                _titles.AddRange(b);
            }).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, t, _, s, _) =>
            {
                _sent.Add(t);
                foreach (var row in s.SelectMany(x => x.Rows)) Assert.True(row.Title.Length <= 24, row.Title);
                _titles.AddRange(s.SelectMany(x => x.Rows).Select(r => r.Title));
            }).Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        _db.Dispose();
        _dbFactory.Dispose();
    }

    private ConversationEngine Engine() => new(_db, Mock.Of<IAiOrderAssistant>(), _sender.Object, Mock.Of<IFounderAlertNotifier>(),
        features: new FeatureOptions { ShortcutButtons = false, SetupNudges = false, ModelFirst = "on", IndustryQuestion = true },
        turn: Mock.Of<ITurnInterpreter>());

    private async Task<Seller> SellerAsync(ConversationState state = ConversationState.Idle, bool onboarded = true)
    {
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Bilal Mart", OnboardingComplete = onboarded, SalesMode = "delivery", Session = new ConversationSession { State = state } };
        _db.Sellers.Add(seller);
        await _db.SaveChangesAsync();
        return seller;
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("no")]
    [InlineData("cancel")]
    [InlineData("done")]
    [InlineData("skip")]
    [InlineData("next")]
    public async Task BareWordWithNothingOpen_SaysNothingIsOpen(string word)
    {
        await SellerAsync();

        await Engine().HandleIncomingMessageAsync(Phone, word, default);

        Assert.Equal(MessageTemplates.Get("engine.nothingopen"), Assert.Single(_sent));
    }

    [Theory]
    [InlineData("skip", true)]
    [InlineData("done", true)]
    [InlineData("cancel", false)]
    [InlineData("Main menu", false)]
    public async Task ShopTypeQuestion_UnderstandsSkipCancelAndMainMenu(string word, bool finishesSetup)
    {
        var seller = await SellerAsync(ConversationState.OnboardingIndustry, onboarded: false);

        await Engine().HandleIncomingMessageAsync(Phone, word, default);

        Assert.DoesNotContain(_sent, m => m.Contains("samajh nahi aaya"));
        Assert.Equal(finishesSetup, seller.OnboardingComplete);
        Assert.Null(seller.BusinessType);
    }

    [Fact]
    public async Task AfterSetup_RowAndButtonTitlesFit()
    {
        var seller = await SellerAsync(ConversationState.OnboardingIndustry, onboarded: false);
        seller.SalesMode = null;

        // The sender mock asserts the WhatsApp title limits.
        await Engine().HandleIncomingMessageAsync(Phone, "industry grocery", default);

        Assert.DoesNotContain(_titles, t => t.EndsWith('…'));
        Assert.Contains(_titles, t => ConversationEngine.ReadSalesMode(t) == "delivery");
    }

    [Theory]
    [MemberData(nameof(IndustryProfileTests.AllProfiles), MemberType = typeof(IndustryProfileTests))]
    public void UnitTipExample_CarriesAUnit(string key)
    {
        var unit = IndustryProfiles.ByKey(key).ExampleUnit;
        var example = MessageTemplates.Get("commands.049", unit, "x").Split('"')[1];

        Assert.True(CommandParser.TryParseProductLine(example, out ProductLine? line), example);
        Assert.Equal(unit, line!.UnitType);
    }

    [Theory]
    [InlineData("audio")]
    [InlineData("image")]
    public async Task MediaFallback_FollowsSellersShop(string type)
    {
        var seller = await SellerAsync();

        await Engine().HandleUnsupportedMediaAsync(Phone, type, default);

        Assert.Contains(IndustryProfiles.Resolve(seller.BusinessType).OrderExample, Assert.Single(_sent));
    }

    [Fact]
    public async Task InterruptedNotice_NamesRecentOrders()
    {
        await SellerAsync();

        await Engine().SendInterruptedNoticeAsync(Phone, voice: true, default);

        var text = Assert.Single(_sent);
        Assert.Contains("voice note", text);
        Assert.Contains("koi naya order save nahi hua", text);
        Assert.True(MessageTranslations.TryTranslate(text, "english", out _), text);
    }
}

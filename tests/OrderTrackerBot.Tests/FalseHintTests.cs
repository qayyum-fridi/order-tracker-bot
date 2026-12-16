using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// A reply must not tell the seller something that is not true: a command that only answers "feature abhi available nahi hai",
// or details "already saved" that were never given.
public class FalseHintTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly List<string> _sent = new();

    public FalseHintTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, b, _, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
    }

    private async Task<string> ReplyToAsync(string message, bool mvpOnly, string? phone = "03001112222", string? address = "Model Town Lahore")
    {
        using var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Boutique", OnboardingComplete = true, Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        var customer = new Customer { SellerId = seller.Id, Name = "Sara", Phone = phone, Address = address };
        db.Orders.Add(new Order
        {
            SellerId = seller.Id, Customer = customer, Status = OrderStatus.Pending, Subtotal = 2400, Total = 2400,
            Items = { new OrderItem { ProductNameSnapshot = "Dupatta", Quantity = 2, UnitPrice = 1200 } }
        });
        await db.SaveChangesAsync();
        var engine = new ConversationEngine(db, Mock.Of<IAiOrderAssistant>(), _sender.Object, Mock.Of<IFounderAlertNotifier>(),
            features: new FeatureOptions { MvpOnly = mvpOnly, ShortcutButtons = false });
        await engine.HandleIncomingMessageAsync(Phone, message, default);
        return string.Join("\n---\n", _sent);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ShippedReply_OffersALabel_OnlyWhenLabelsRun(bool mvpOnly, bool offered)
    {
        var reply = await ReplyToAsync("mark 1 shipped", mvpOnly);
        Assert.Contains("SHIPPED", reply);
        Assert.Equal(offered, reply.Contains("label 1"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DayAccount_OffersTheDrawer_OnlyWhenTheDrawerRuns(bool mvpOnly, bool offered)
    {
        var reply = await ReplyToAsync("aaj ka hisaab", mvpOnly);
        Assert.Contains("Aaj ka hisaab", reply);
        Assert.Equal(offered, reply.Contains("drawer open"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UnpaidList_OffersAPaymentLink_OnlyWhenLinksRun(bool mvpOnly, bool offered)
    {
        var reply = await ReplyToAsync("unpaid orders", mvpOnly);
        Assert.Contains("Unpaid Orders", reply);
        Assert.Equal(offered, reply.Contains("payment link"));
    }

    [Theory]
    [InlineData("03001112222", "Model Town Lahore", true)]
    [InlineData(null, null, false)]
    [InlineData("03001112222", null, false)]
    [InlineData(null, "Model Town Lahore", false)]
    public async Task OrderForCustomer_SaysDetailsAreSaved_OnlyWhenBothAre(string? phone, string? address, bool said)
    {
        var reply = await ReplyToAsync("order for Sara", mvpOnly: true, phone, address);
        Assert.Contains("Sara ke liye order", reply);
        Assert.Equal(said, reply.Contains("pehle se saved"));
    }

    public void Dispose() => _dbFactory.Dispose();
}

using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

public class SpokenPriceTests : IDisposable
{
    private readonly TestDbContextFactory _dbFactory = new();
    public void Dispose() => _dbFactory.Dispose();

    [Theory]
    [InlineData("اس کی قیمت بارہ سو روپے", 1200)]
    [InlineData("پندرہ سو", 1500)]
    [InlineData("پینتیس سو", 3500)]
    [InlineData("تین ہزار پانچ سو", 3500)]
    [InlineData("ڈیڑھ ہزار", 1500)]
    [InlineData("ڈھائی ہزار", 2500)]
    [InlineData("اڑھائی ہزار", 2500)]
    [InlineData("پانچ ہزار", 5000)]
    [InlineData("ساڑھے چار سو", 450)]
    [InlineData("ساڑھے تین سو", 350)]
    [InlineData("ساڑھے چار ہزار", 4500)]
    [InlineData("سوا دو ہزار", 2250)]
    [InlineData("سوا سو", 125)]
    [InlineData("پونے پانچ ہزار", 4750)]
    [InlineData("پونے دو سو", 175)]
    [InlineData("پونے تین ہزار", 2750)]
    [InlineData("اٹھارہ سو پچاس", 1850)]
    [InlineData("پچیس ہزار تین سو", 25300)]
    [InlineData("1250", 1250)]
    [InlineData("pachas rupay", 50)]
    [InlineData("پچاس روپے", 50)]
    [InlineData("barah sau pacchas", 1250)]
    [InlineData("barah sau", 1200)]
    [InlineData("paintis sau", 3500)]
    [InlineData("teen hazar paanch sau", 3500)]
    [InlineData("saade teen hazar", 3500)]
    [InlineData("sawa do hazar", 2250)]
    [InlineData("paune paanch hazar", 4750)]
    [InlineData("dedh sau", 150)]
    [InlineData("dhai hazar", 2500)]
    [InlineData("ڈیڑھ سو", 150)]
    [InlineData("price dedh sau rupay", 150)]
    [InlineData("two thousand five hundred", 2500)]
    [InlineData("lagbhag barah sau rupay", 1200)]
    public void Reads_amount(string text, decimal expected) => Assert.Equal(expected, SpokenNumbers.PriceAmount(text));

    [Theory]
    [InlineData("kuch bhi")]
    [InlineData("barah sau ya pandrah sau")]
    [InlineData("barah sau nahi, pandrah sau")]
    public void Refuses_when_not_one_clear_amount(string text) => Assert.NotEqual(1200m, SpokenNumbers.PriceAmount(text));

    [Theory]
    [InlineData("اس کی قیمت بارہ سو روپے", 1200)]
    [InlineData("3500", 3500)]
    [InlineData("sawa do hazar", 2250)]
    public async Task The_price_step_reads_a_spoken_price(string said, decimal price)
    {
        const string phone = "923001234567";
        using var db = _dbFactory.CreateContext();
        var ctx = new SessionContextData
        {
            PendingMissingField = "NewProductPrice", PendingNewProductName = "Chadar",
            PendingOrder = new PendingOrderData { CustomerName = "Munir", Phone = "03001234567",
                Items = { new PendingOrderItemData { ProductName = "Chadar", Quantity = 1, UnitPrice = -1 } } },
        };
        db.Sellers.Add(new Seller { WhatsAppPhoneNumber = phone, BusinessName = "Shop", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.AwaitingOrderMissingFields, ContextJson = ctx.ToJson(), UpdatedAt = DateTime.UtcNow } });
        await db.SaveChangesAsync();
        var sent = new List<string>();
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(x => x.SendTextMessageAsync(phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => sent.Add(t)).Returns(Task.CompletedTask);
        var engine = new ConversationEngine(db, Mock.Of<IAiOrderAssistant>(), sender.Object, Mock.Of<IFounderAlertNotifier>());

        await engine.HandleIncomingMessageAsync(phone, said, default);

        Assert.DoesNotContain(sent, m => m.Contains("price sirf number mein"));
        Assert.Equal(price, (await db.Products.SingleAsync(p => p.Name == "Chadar")).Price);
    }
}

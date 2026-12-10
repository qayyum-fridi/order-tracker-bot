using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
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

    private async Task<(AppDbContext Db, ConversationEngine Engine, List<string> Sent)> PriceAskedAsync(string field = "NewProductPrice")
    {
        const string phone = "923001234567";
        var db = _dbFactory.CreateContext();
        var ctx = new SessionContextData
        {
            PendingMissingField = field, PendingNewProductName = "Stole",
            PendingOrder = new PendingOrderData { CustomerName = "Munir", Phone = field == "Phone" ? null : "03001234567",
                Items = { new PendingOrderItemData { ProductName = "Stole", Quantity = 1, UnitPrice = -1 } } },
        };
        db.Sellers.Add(new Seller { WhatsAppPhoneNumber = phone, BusinessName = "Shop", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.AwaitingOrderMissingFields, ContextJson = ctx.ToJson(), UpdatedAt = DateTime.UtcNow } });
        await db.SaveChangesAsync();
        var sent = new List<string>();
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(x => x.SendTextMessageAsync(phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(x => x.SendButtonsMessageAsync(phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => sent.Add(b)).Returns(Task.CompletedTask);
        var ai = new Mock<IAiOrderAssistant>();
        ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        return (db, new ConversationEngine(db, ai.Object, sender.Object, Mock.Of<IFounderAlertNotifier>()), sent);
    }

    [Theory]
    [InlineData("Sara, 1 shirt, code FLAT300")]
    [InlineData("Ali, 1 shirt, advance 5000")]
    public async Task A_new_order_never_loops_on_the_price_error(string order)
    {
        var (db, engine, sent) = await PriceAskedAsync();
        for (var i = 0; i < 3; i++) await engine.HandleIncomingMessageAsync("923001234567", order, default);
        Assert.DoesNotContain(sent, m => m.Contains("Maaf kijiye, price sirf number mein"));
        Assert.Equal(order, SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson).ClashText);
    }

    [Fact]
    public async Task A_wrong_price_gets_guidance_with_buttons_naming_what_is_pending()
    {
        var (db, engine, sent) = await PriceAskedAsync();
        await engine.HandleIncomingMessageAsync("923001234567", "pata nahi", default);
        Assert.Contains(sent, m => m.Contains("\"Stole\" ki price pending") && m.Contains("barah sau") && m.Contains("cancel"));
        Assert.DoesNotContain(sent, m => m.Contains("Maaf kijiye, price sirf number mein"));
    }

    [Fact]
    public async Task The_stuck_cancel_tap_drops_the_draft()
    {
        var (db, engine, _) = await PriceAskedAsync();
        await engine.HandleIncomingMessageAsync("923001234567", ConversationEngine.StuckCancelTap, default);
        Assert.Null(SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson).PendingOrder);
        Assert.Equal(ConversationState.Idle, db.Sessions.AsNoTracking().Single().State);
    }

    [Theory]
    [InlineData("NewProductPrice")]
    [InlineData("Phone")]
    public async Task A_new_order_where_a_field_is_asked_is_held_not_taken_as_the_field(string field)
    {
        var (db, engine, sent) = await PriceAskedAsync(field);
        await engine.HandleIncomingMessageAsync("923001234567", "Sara, 1 shirt, code FLAT300", default);
        var ctx = SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson);
        Assert.DoesNotContain(sent, m => m.Contains("price sirf number mein"));
        Assert.Equal("Sara, 1 shirt, code FLAT300", ctx.ClashText);
        Assert.NotNull(ctx.PendingOrder);                                       // the draft is untouched
        Assert.Equal(field, ctx.PendingMissingField);
        Assert.Contains(sent, m => m.Contains("discard"));

        await engine.HandleIncomingMessageAsync("923001234567", ConversationEngine.ClashFinishTap, default);
        ctx = SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson);
        Assert.Null(ctx.ClashText);
        Assert.NotNull(ctx.PendingOrder);
    }

    [Fact]
    public async Task Discarding_runs_the_new_order_and_drops_the_old_draft()
    {
        var (db, engine, _) = await PriceAskedAsync();
        await engine.HandleIncomingMessageAsync("923001234567", "Sara, 1 shirt, code FLAT300", default);
        await engine.HandleIncomingMessageAsync("923001234567", ConversationEngine.ClashDiscardTap, default);
        var ctx = SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson);
        Assert.Null(ctx.ClashText);
        Assert.NotEqual("Munir", ctx.PendingOrder?.CustomerName);
    }

    [Theory]
    [InlineData("1200")]
    [InlineData("اس کی قیمت بارہ سو روپے")]
    [InlineData("barah sau")]
    public async Task A_real_price_is_still_the_answer(string said)
    {
        var (db, engine, sent) = await PriceAskedAsync();
        await engine.HandleIncomingMessageAsync("923001234567", said, default);
        Assert.Equal(1200m, (await db.Products.SingleAsync(p => p.Name == "Stole")).Price);
        Assert.Null(SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson).ClashText);
    }
}

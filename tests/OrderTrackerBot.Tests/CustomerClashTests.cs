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

// An unsaved draft plus a separate "new customer" request: the request is held and the seller picks; the draft is never overwritten or fed the sentence.
public class CustomerClashTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();

    public void Dispose() => _dbFactory.Dispose();

    [Theory]
    [InlineData("Naya customer Zia add karo", "Zia")]
    [InlineData("customer Zia add karo 03001234567", "Zia")]
    [InlineData("Zia ko grahak banao", "Zia")]
    public void Reads_create_customer(string text, string name)
    {
        Assert.True(ConversationEngine.TryReadCreateCustomer(text, out var read, out _));
        Assert.Equal(name, read);
    }

    [Theory]
    [InlineData("Munir ka order")]
    [InlineData("Zia ka order banao customer ke liye")]
    [InlineData("+ 1 aur")]
    [InlineData("03001234567")]
    public void Ignores_non_create(string text) => Assert.False(ConversationEngine.TryReadCreateCustomer(text, out _, out _));

    private async Task<(AppDbContext Db, ConversationEngine Engine)> OpenDraftAsync()
    {
        var db = _dbFactory.CreateContext();
        var ctx = new SessionContextData
        {
            PendingOrder = new PendingOrderData { CustomerName = "Munir", Items = { new PendingOrderItemData { ProductName = "Shirt", Quantity = 1, UnitPrice = 1800 } } },
        };
        db.Sellers.Add(new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Shop", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.AwaitingOrderConfirmation, ContextJson = ctx.ToJson(), UpdatedAt = DateTime.UtcNow } });
        await db.SaveChangesAsync();
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        var ai = new Mock<IAiOrderAssistant>();
        return (db, new ConversationEngine(db, ai.Object, sender.Object, Mock.Of<IFounderAlertNotifier>()));
    }

    private static SessionContextData Ctx(AppDbContext db) => SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson);

    [Fact]
    public async Task Clash_holds_request_and_keeps_draft()
    {
        var (db, engine) = await OpenDraftAsync();
        await engine.HandleIncomingMessageAsync(Phone, "Naya customer Zia add karo", default);
        var ctx = Ctx(db);
        Assert.NotNull(ctx.PendingOrder);
        Assert.Equal("Munir", ctx.PendingOrder!.CustomerName);
        Assert.Single(ctx.PendingOrder.Items);
        Assert.Equal("Zia", ctx.ClashRequest?.Action.Customer?.Name);
        Assert.Contains(_sent, m => m.Contains("Zia") && m.Contains("discard"));
    }

    [Fact]
    public async Task Finish_first_queues_request_and_keeps_draft()
    {
        var (db, engine) = await OpenDraftAsync();
        await engine.HandleIncomingMessageAsync(Phone, "Naya customer Zia add karo", default);
        await engine.HandleIncomingMessageAsync(Phone, ConversationEngine.ClashFinishTap, default);
        var ctx = Ctx(db);
        Assert.Null(ctx.ClashRequest);
        Assert.NotNull(ctx.PendingOrder);
        Assert.Single(ctx.ModelQueue);
    }

    [Fact]
    public async Task Discard_drops_draft_and_adds_customer()
    {
        var (db, engine) = await OpenDraftAsync();
        await engine.HandleIncomingMessageAsync(Phone, "Naya customer Zia add karo", default);
        await engine.HandleIncomingMessageAsync(Phone, ConversationEngine.ClashDiscardTap, default);
        var ctx = Ctx(db);
        Assert.Null(ctx.PendingOrder);
        Assert.Null(ctx.ClashRequest);
        Assert.Contains(db.Customers, c => c.Name == "Zia");
    }
}

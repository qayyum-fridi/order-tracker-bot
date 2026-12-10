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
    private readonly Mock<IWhatsAppSender> _sender = new();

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

    [Theory]
    [InlineData("customer Kamran add mat karna, number nahi hai", "Kamran")]
    [InlineData("naya customer Kamran add mat karna", "Kamran")]
    public void Reads_negation_and_clean_name(string text, string name)
    {
        Assert.True(ConversationEngine.IsNegatedCustomerRequest(text, out var read));
        Assert.Equal(name, read);
        Assert.False(ConversationEngine.TryReadCreateCustomer(text, out _, out _));
    }

    [Fact]
    public void Clean_name_ignores_trailing_remarks()
    {
        Assert.True(ConversationEngine.TryReadCreateCustomer("customer Kamran add karo, number nahi hai", out var n, out _));
        Assert.Equal("Kamran", n);
    }

    [Fact]
    public async Task Negated_request_keeps_draft_and_creates_nothing()
    {
        var (db, engine) = await OpenDraftAsync();
        await engine.HandleIncomingMessageAsync(Phone, "customer Kamran add mat karna, number nahi hai", default);
        var ctx = Ctx(db);
        Assert.NotNull(ctx.PendingOrder);
        Assert.Null(ctx.ClashRequest);
        Assert.Empty(db.Customers);
        Assert.Contains(_sent, m => m.Contains("Kamran") && m.Contains("add nahi kiya"));
    }

    [Fact]
    public async Task A_command_never_silently_drops_the_draft()
    {
        var (db, engine) = await OpenDraftAsync();
        await engine.HandleIncomingMessageAsync(Phone, "orders today", default);
        Assert.NotNull(Ctx(db).PendingOrder);
        Assert.DoesNotContain(_sent, m => m.Contains("cancel kar diya"));
    }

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
        var sender = _sender;
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        var ai = new Mock<IAiOrderAssistant>();
        // A model that reads every short word as "no": the buttons must not depend on it.
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TurnAction { Action = TurnAction.RejectAction });
        var features = new FeatureOptions { ModelFirst = "on", ConfirmButtons = true };
        return (db, new ConversationEngine(db, ai.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), features: features, turn: turn.Object));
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

    [Fact]
    public async Task Edit_tap_opens_edit_menu_not_cancel_question()
    {
        var (db, engine) = await OpenDraftAsync();
        await engine.HandleIncomingMessageAsync(Phone, ConversationEngine.ConfirmButtonLabels[1], default);
        Assert.DoesNotContain(_sent, m => m.Contains(MessageTemplates.Get("midflow.cancelask")));
        Assert.NotNull(Ctx(db).PendingOrder);
        _sender.Verify(x => x.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Cancel_tap_asks_before_discarding()
    {
        var (db, engine) = await OpenDraftAsync();
        await engine.HandleIncomingMessageAsync(Phone, ConversationEngine.ConfirmButtonLabels[2], default);
        Assert.NotNull(Ctx(db).PendingOrder);
        Assert.Contains(_sent, m => m.Contains(MessageTemplates.Get("midflow.cancelask")));
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, db.Sessions.AsNoTracking().Single().State);
    }
}

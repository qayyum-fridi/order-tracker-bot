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

// "Edit" on the order draft is a tap list; a tapped row asks for one value and the next plain message is that value.
public class DraftEditMenuTests : IDisposable
{
    private const string Phone = "923001234567";
    private const string Draft = "new order: Sara Khan, Shirt 2, 03001112222, Model Town Lahore";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly List<string> _text = new();
    private readonly List<string> _buttonBodies = new();
    private readonly List<string> _rowIds = new();

    public DraftEditMenuTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _text.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _buttonBodies.Add(b)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, _, _, sections, _) =>
            {
                _rowIds.Clear();
                _rowIds.AddRange(sections.SelectMany(s => s.Rows).Select(r => r.Id));
                Assert.All(sections.SelectMany(s => s.Rows), r => Assert.True(r.Title.Length <= 24, r.Title));
                Assert.True(_rowIds.Count <= 10);
            }).Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), Draft, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order",
                IsOrderAttempt = true,
                Order = new AiOrderDraft
                {
                    CustomerName = "Sara Khan",
                    Phone = "03001112222",
                    Address = "Model Town Lahore",
                    Items = { new AiOrderItemDraft { ProductName = "Shirt", Quantity = 2 } }
                }
            });
    }

    private async Task<(ConversationEngine Engine, AppDbContext Db)> DraftAsync(bool buttons = true)
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collections", OnboardingComplete = true, Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        db.Products.Add(new Product { SellerId = seller.Id, Name = "Shirt", Price = 1800 });
        await db.SaveChangesAsync();
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(),
            features: new FeatureOptions { ShortcutButtons = false, ConfirmButtons = buttons });
        await engine.HandleIncomingMessageAsync(Phone, Draft, default);
        return (engine, db);
    }

    [Fact]
    public async Task Edit_ShowsATapList_WithNoRemoveRowForASingleItemDraft()
    {
        var (engine, db) = await DraftAsync();
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, "edit", default);

        Assert.Contains("draft-edit:phone", _rowIds);
        Assert.Contains("draft-edit:qty", _rowIds);
        Assert.DoesNotContain("draft-edit:remove", _rowIds);
    }

    [Fact]
    public async Task TappedPhoneRow_AsksForTheValue_AndThePlainNumberUpdatesTheDraft()
    {
        var (engine, db) = await DraftAsync();
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, "edit", default);
        _text.Clear(); _buttonBodies.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "draft-edit:phone", default);
        Assert.Contains(_text, m => m.Contains("phone number likhein"));

        await engine.HandleIncomingMessageAsync(Phone, "03009998888", default);
        Assert.Contains(_buttonBodies, b => b.Contains("03009998888"));
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, db.Sessions.Single().State);
        Assert.Equal(0, await db.Orders.CountAsync()); // nothing saved until Save
    }

    [Fact]
    public async Task TappedQuantityRow_TakesAPlainNumber_AndABadOneKeepsAsking()
    {
        var (engine, db) = await DraftAsync();
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, "draft-edit:qty", default);

        _text.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "kuch bhi", default);
        Assert.Contains(_text, m => m.Contains("Sirf number likhein"));

        _buttonBodies.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "3", default);
        Assert.Contains(_buttonBodies, b => b.Contains("3 ×") && b.Contains("5,400"));
    }

    [Fact]
    public async Task TappingSave_WhileAValueIsAwaited_SavesInsteadOfBecomingTheValue()
    {
        var (engine, db) = await DraftAsync();
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, "draft-edit:name", default);

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        Assert.Equal(1, await db.Orders.CountAsync());
        Assert.Equal("Sara Khan", (await db.Customers.SingleAsync()).Name);
    }

    [Fact]
    public async Task WithButtonsOff_EditStillSendsTheTypedGuide()
    {
        var (engine, db) = await DraftAsync(buttons: false);
        using var _ = db;
        _text.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "edit", default);

        Assert.Contains(_text, m => m.Contains("item 1 qty 3"));
        Assert.Empty(_rowIds);
    }

    [Fact]
    public async Task Edit_OffersAPriceRow()
    {
        var (engine, db) = await DraftAsync();
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, "edit", default);

        Assert.Contains("draft-edit:price", _rowIds);
    }

    // A discount or a markup on one line of the draft: this order only, the catalog price stays.
    [Fact]
    public async Task TappedPriceRow_TakesAPlainNumber_SavesThatPriceOnTheOrder_AndLeavesTheCatalog()
    {
        var (engine, db) = await DraftAsync();
        using var _ = db;
        _text.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "draft-edit:price", default);
        Assert.Contains(_text, m => m.Contains("catalog nahi badlegi"));

        _text.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "kuch bhi", default);
        Assert.Contains(_text, m => m.Contains("Sirf number likhein"));

        _buttonBodies.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "1500", default);
        Assert.Contains(_buttonBodies, b => b.Contains("2 ×") && b.Contains("3,000"));
        Assert.Equal(0, await db.Orders.CountAsync());

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        var item = await db.OrderItems.SingleAsync();
        Assert.Equal(1500m, item.UnitPrice);
        Assert.Equal(1800m, (await db.Products.SingleAsync()).Price);
        Assert.Equal(3000m, (await db.Orders.SingleAsync()).Subtotal);
    }

    [Fact]
    public async Task TypedItemPrice_ChangesThatLine_AndAMarkupWorksToo()
    {
        var (engine, db) = await DraftAsync();
        using var _ = db;

        _buttonBodies.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "item 1 price 2500", default);

        Assert.Contains(_buttonBodies, b => b.Contains("5,000"));
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, db.Sessions.Single().State);
    }

    [Fact]
    public async Task TypedItemPrice_ForAMissingItem_IsRefused_AndTheDraftStays()
    {
        var (engine, db) = await DraftAsync();
        using var _ = db;

        _text.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "item 5 price 100", default);

        Assert.Contains(_text, m => m.Contains("5"));
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, db.Sessions.Single().State);
        Assert.Equal(0, await db.Orders.CountAsync());
    }

    public void Dispose() => _dbFactory.Dispose();
}

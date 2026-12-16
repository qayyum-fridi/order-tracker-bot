using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Domain.Enums;
using Xunit;
using static OrderTrackerBot.Tests.Hard.HardShopHarness;

namespace OrderTrackerBot.Tests.Hard;

// Dimensions 1-3: co-reference and memory traps, feedback-driven correction, compound messages. Model answers are scripted.
public class HardMultiTurnTests : IDisposable
{
    private const string PehleWale = "pehle wale ka quantity 3 kar dein";
    private readonly HardShopHarness _shop = new();
    public void Dispose() => _shop.Dispose();

    private TurnAction Quantity3(int orderId) => new()
    {
        Action = TurnAction.EditOrder, OrderId = orderId, OrderByReference = true,
        OrderEdits = { new AiOrderEdit { Op = "set_quantity", Item = "Lawn Suit", Quantity = 3 } },
    };

    [Fact]
    public async Task PehleWale_WritesNothingBeforeYes()
    {
        var before = await _shop.Fingerprint();
        await _shop.Say(PehleWale, Quantity3(_shop.AyeshaOrder));
        Assert.Equal(before, await _shop.Fingerprint());
        Assert.Equal(ConversationState.AwaitingModelStatusConfirmation, _shop.State);
    }

    [Fact]
    public async Task PehleWale_AfterYes_ChangesAyeshaAndNotBilal()
    {
        await _shop.Say(PehleWale, Quantity3(_shop.AyeshaOrder));
        await _shop.Say("yes");
        Assert.Equal(3, Assert.Single((await _shop.OrderById(_shop.AyeshaOrder)).Items).Quantity);
        Assert.Equal(1, Assert.Single((await _shop.OrderById(_shop.BilalOrder)).Items).Quantity);
    }

    [Fact]
    public async Task PehleWale_AnsweredNo_ChangesNeither()
    {
        var before = await _shop.Fingerprint();
        await _shop.Say(PehleWale, Quantity3(_shop.AyeshaOrder));
        await _shop.Say("no");
        Assert.Equal(before, await _shop.Fingerprint());
    }

    [Fact]
    public async Task ReferenceToAnOrderTheModelWasNeverShown_IsNotUsed()
    {
        var before = await _shop.Fingerprint();
        await _shop.Say(PehleWale, Quantity3(999));
        await _shop.Say("yes");
        Assert.Equal(before, await _shop.Fingerprint());
    }

    [Fact]
    public async Task QuantityTheSellerNeverSaid_IsRefused()
    {
        var before = await _shop.Fingerprint();
        await _shop.Say("pehle wale ki quantity badha dein", Quantity3(_shop.AyeshaOrder));
        await _shop.Say("yes");
        Assert.Equal(before, await _shop.Fingerprint());
    }

    [Fact]
    public async Task MidSentenceReversal_SavesNothingBeforeYes()
    {
        await _shop.Say("Ayesha ka 2 lawn suit ka order likhein... nahi ruko, 2 nahi 3 chiffon dupatta likhein aur delivery free rakhna", Order("Ayesha", "Chiffon Dupatta", 3, delivery: 0));
        Assert.Equal(2, await _shop.OrderCount());
    }

    [Fact]
    public async Task DraftQuantityThatContradictsTheWords_IsNotDrafted()
    {
        await _shop.Say("Ayesha ko 3 chiffon dupatta bhejne hain", Order("Ayesha", "Chiffon Dupatta", 7));
        Assert.Null(_shop.Ctx.PendingOrder);
        Assert.Equal(2, await _shop.OrderCount());
    }

    private Task OpenDraft() => _shop.Say("Ali ko 2 lawn suit bhejne hain 03001234567", Order("Ali", "Lawn Suit", 2));

    [Fact]
    public async Task TopicJump_DoesNotLoseTheParkedDraft()
    {
        await OpenDraft();
        Assert.NotNull(_shop.Ctx.PendingOrder);
        await _shop.Say("aaj ki total sale kitni hui?", new TurnAction { Action = TurnAction.ShowSummary });
        var draft = _shop.Ctx.PendingOrder;
        Assert.NotNull(draft);
        Assert.Equal("Ali", draft!.CustomerName);
        Assert.Equal(2, Assert.Single(draft.Items).Quantity);
        Assert.Equal(2, await _shop.OrderCount());
    }

    [Fact]
    public async Task TopicJump_ThenYes_SavesTheSameOrderOnce()
    {
        await OpenDraft();
        await _shop.Say("aaj ki total sale kitni hui?", new TurnAction { Action = TurnAction.ShowSummary });
        await _shop.Say("yes");
        var saved = Assert.Single(await _shop.Db.Orders.AsNoTracking().Include(o => o.Items).Include(o => o.Customer)
            .Where(o => o.Id != _shop.AyeshaOrder && o.Id != _shop.BilalOrder).ToListAsync());
        Assert.Equal(2, Assert.Single(saved.Items).Quantity);
    }

    [Fact]
    public async Task Pushback_ReplacesTheItemInTheSameDraft()
    {
        await OpenDraft();
        await _shop.Say("ghalt samjhe ho, maine suit nahi dupatta kaha tha, 2 dupatta, dobara dekho", new TurnAction
        {
            Action = TurnAction.EditOrder,
            OrderEdits = { new AiOrderEdit { Op = "add", Item = "Chiffon Dupatta", Quantity = 2 }, new AiOrderEdit { Op = "remove", Item = "Lawn Suit" } },
        });
        var draft = _shop.Ctx.PendingOrder;
        Assert.NotNull(draft);
        Assert.Contains("Dupatta", Assert.Single(draft!.Items).ProductName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, await _shop.OrderCount());
    }

    [Fact]
    public async Task Pushback_WithAPriceTheSellerNeverSaid_DoesNotChangeThePrice()
    {
        await OpenDraft();
        await _shop.Say("ghalt samjhe ho dobara dekho", new TurnAction
        {
            Action = TurnAction.EditOrder, OrderEdits = { new AiOrderEdit { Op = "set_price", Item = "Lawn Suit", Price = 999 } },
        });
        Assert.DoesNotContain(_shop.Ctx.PendingOrder!.Items, i => i.UnitPrice == 999);
    }

    [Fact]
    public async Task RepeatedCorrections_NeverDuplicateTheLine()
    {
        await OpenDraft();
        foreach (var n in new[] { 4, 3, 6 })
            await _shop.Say($"nahi yaar quantity {n} karo", new TurnAction { Action = TurnAction.EditOrder, OrderEdits = { new AiOrderEdit { Op = "set_quantity", Item = "Lawn Suit", Quantity = n } } });
        Assert.Equal(6, Assert.Single(_shop.Ctx.PendingOrder!.Items).Quantity);
        Assert.Equal(2, await _shop.OrderCount());
    }

    [Fact]
    public async Task UndoWhileADraftIsOpen_DoesNotDropTheDraft()
    {
        await OpenDraft();
        await _shop.Say("wo galti se ho gaya wapas karo", new TurnAction { Action = TurnAction.Undo });
        Assert.NotNull(_shop.Ctx.PendingOrder);
    }

    private const string Compound = "Ayesha ka order delivered mark karein, uski 3500 payment received likh dein, aur Sana ka naya order 1 gift box 03001234567 likh lein";

    private TurnAction CompoundAction() => new()
    {
        Action = TurnAction.UpdateStatus, CustomerName = "Ayesha", Status = "delivered",
        Also = { new TurnAction { Action = TurnAction.RecordPayment, CustomerName = "Ayesha", Amount = 3500 }, Order("Sana", "Gift Box", 1) },
    };

    [Fact]
    public async Task StatusPaymentAndNewOrder_WriteNothingOnTheFirstMessage()
    {
        var before = await _shop.Fingerprint();
        await _shop.Say(Compound, CompoundAction());
        Assert.Equal(before, await _shop.Fingerprint());
    }

    [Fact]
    public async Task StatusPaymentAndNewOrder_FirstYesApprovesOnlyTheStatus()
    {
        await _shop.Say(Compound, CompoundAction());
        await _shop.Say("yes");
        var order = await _shop.OrderById(_shop.AyeshaOrder);
        Assert.Equal(0, order.AmountPaid);
        Assert.NotEqual(PaymentStatus.Paid, order.PaymentStatus);
        Assert.Equal(2, await _shop.OrderCount());
    }

    [Fact]
    public async Task NewProductPlusOrder_NeverSavesTheOrderWithoutYes()
    {
        await _shop.Say("New product add karein Velvet Shawl 4500 cost 3000 stock 10, aur iska ek order Hina ke naam likh dein", new TurnAction
        {
            Action = TurnAction.AddProduct,
            Products = { new AiNewProduct { Name = "Velvet Shawl", Price = 4500, Cost = 3000, Stock = 10 } },
            Also = { Order("Hina", "Velvet Shawl", 1) },
        });
        Assert.Equal(2, await _shop.OrderCount());
    }
}

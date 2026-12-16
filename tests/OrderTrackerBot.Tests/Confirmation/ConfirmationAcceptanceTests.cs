using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests.Confirmation;

// P0 acceptance tests (target behaviour). Opt-in: OTB_CONFIRM_ACCEPT=1. See ConfirmationHarness for the rules they encode.
// Coverage so far: order draft, pending product, cancel, bulk status, corrupt context, concurrency, send failure.
// Not yet written (P0 follow-up): multi-order, duplicate, COD, loyalty, delete-customer, support reply (incl. destination/text change),
// model confirm, reset, import (undo log in the same save), voice cursor, SaveChanges fault injection, cross-instance claim.
public class ConfirmationAcceptanceTests : IDisposable
{
    private readonly ConfirmationHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private async Task AssertOrderDraftPreservedAsync()
    {
        var (state, ctx) = await _h.SessionAsync();
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, state);
        Assert.NotNull(ctx.PendingOrder);
    }

    // ---------------------------------------------------------------- order draft

    [Theory]
    [InlineData("ok")]
    [InlineData("okay")]
    [InlineData("theek hai")]
    [InlineData("👍")]
    [InlineData("✅")]
    [InlineData("yes please")]
    [InlineData("yess")]
    public async Task Order_acknowledgements_never_save_and_keep_the_draft(string reply)
    {
        await _h.OnboardAsync();
        await _h.SendAsync("ORDER Shirt 2");
        _h.ClearSent();

        await _h.SendAsync(reply);

        Assert.Equal(0, await _h.OrderCountAsync());
        await AssertOrderDraftPreservedAsync();
        Assert.NotEmpty(_h.Sent); // the merchant is told what is still waiting
    }

    [AcceptanceTheory]
    [InlineData("yes")]
    [InlineData("Yes.")]
    [InlineData("haan")]
    [InlineData("hanji")]
    [InlineData("ہاں")]
    public async Task Order_explicit_yes_variants_save_exactly_one_order(string reply)
    {
        await _h.OnboardAsync();
        await _h.SendAsync("ORDER Shirt 2");

        await _h.SendAsync(reply);

        Assert.Equal(1, await _h.OrderCountAsync());
    }

    [Fact]
    public async Task Order_an_AI_that_reads_free_text_as_yes_cannot_authorise_the_write()
    {
        _h.Features.DynamicAnswers = true;
        _h.Ai.Setup(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiYesNoReading { Answer = "yes", Quote = "haan" });
        await _h.OnboardAsync();
        await _h.SendAsync("ORDER Shirt 2");

        await _h.SendAsync("haan bhai kar do");

        Assert.Equal(0, await _h.OrderCountAsync());
        await AssertOrderDraftPreservedAsync();
    }

    [AcceptanceTheory]
    [InlineData("kal mausam kaisa hai")]
    [InlineData("shukriya")]
    [InlineData("hmm")]
    public async Task Order_stray_text_keeps_the_draft(string stray)
    {
        await _h.OnboardAsync();
        await _h.SendAsync("ORDER Shirt 2");

        await _h.SendAsync(stray);

        Assert.Equal(0, await _h.OrderCountAsync());
        await AssertOrderDraftPreservedAsync();
    }

    [Fact]
    public async Task Order_a_late_yes_after_the_window_saves_nothing()
    {
        await _h.OnboardAsync();
        await _h.SendAsync("ORDER Shirt 2");
        _h.Clock.Advance(DraftConfirmation.Window + TimeSpan.FromSeconds(1));

        await _h.SendAsync("yes");

        Assert.Equal(0, await _h.OrderCountAsync());
    }

    [Fact]
    public async Task Order_stray_messages_do_not_extend_the_clock()
    {
        await _h.OnboardAsync();
        await _h.SendAsync("ORDER Shirt 2");
        _h.Clock.Advance(DraftConfirmation.Window - TimeSpan.FromMinutes(1));
        await _h.SendAsync("hmm");
        _h.Clock.Advance(TimeSpan.FromMinutes(2));

        await _h.SendAsync("yes");

        Assert.Equal(0, await _h.OrderCountAsync());
    }

    [AcceptanceFact]
    public async Task Order_a_changed_preview_restarts_the_ten_minutes()
    {
        await _h.OnboardAsync();
        await _h.SendAsync("ORDER Shirt 2");
        _h.Clock.Advance(TimeSpan.FromMinutes(9));
        await _h.SendAsync("phone 03001112233"); // a real edit: a new preview is shown
        Assert.Contains(_h.Sent, m => m.Contains("03001112233"));
        _h.Clock.Advance(TimeSpan.FromMinutes(9)); // 18 minutes after the first ask, 9 after the latest preview

        await _h.SendAsync("yes");

        Assert.Equal(1, await _h.OrderCountAsync());
    }

    [AcceptanceFact]
    public async Task Order_the_thirty_minute_absolute_limit_cannot_be_extended_by_edits()
    {
        await _h.OnboardAsync();
        await _h.SendAsync("ORDER Shirt 2");
        foreach (var phone in new[] { "03001110001", "03001110002", "03001110003" })
        {
            _h.Clock.Advance(TimeSpan.FromMinutes(9));
            await _h.SendAsync($"phone {phone}");
        }
        _h.Clock.Advance(TimeSpan.FromMinutes(4)); // 31 minutes after the first ask, only 4 after the latest preview

        await _h.SendAsync("yes");

        Assert.Equal(0, await _h.OrderCountAsync());
    }

    [AcceptanceFact]
    public async Task Order_two_yes_messages_with_different_ids_write_once()
    {
        await _h.OnboardAsync();
        await _h.SendAsync("ORDER Shirt 2");

        await Task.WhenAll(_h.DeliverAsync("wamid.a", "yes"), _h.DeliverAsync("wamid.b", "yes"));

        Assert.Equal(1, await _h.OrderCountAsync());
        using var db = _h.NewDb();
        Assert.Equal(98, (await db.Products.SingleAsync(p => p.Name == "Shirt")).StockQty);
    }

    [AcceptanceFact]
    public async Task Order_a_failed_success_reply_does_not_repeat_the_write()
    {
        await _h.OnboardAsync();
        await _h.SendAsync("ORDER Shirt 2");
        _h.FailNextSendWhen = text => text.Contains("Order saved");

        var failure = await Record.ExceptionAsync(() => _h.SendAsync("yes"));
        Assert.IsType<HttpRequestException>(failure); // the injected send failure really happened, after the order committed
        await _h.SendAsync("yes");

        Assert.Equal(1, await _h.OrderCountAsync());
        using var db = _h.NewDb();
        Assert.Equal(98, (await db.Products.SingleAsync(p => p.Name == "Shirt")).StockQty);
    }

    // ---------------------------------------------------------------- pending product

    [Theory]
    [InlineData("ok")]
    [InlineData("👍")]
    public async Task Product_acknowledgements_keep_the_draft_and_a_yes_still_saves_it(string reply)
    {
        await _h.OnboardAsync();
        await _h.SendAsync("Kurta - 2200");

        await _h.SendAsync(reply);

        Assert.Equal(0, await _h.ProductCountAsync("Kurta"));
        Assert.NotNull((await _h.SessionAsync()).Ctx.PendingProductJson);

        await _h.SendAsync("yes");
        Assert.Equal(1, await _h.ProductCountAsync("Kurta"));
    }

    [AcceptanceTheory]
    [InlineData("theek hai")]
    [InlineData("yes please")]
    [InlineData("kal mausam kaisa hai")]
    public async Task Product_acknowledgements_and_stray_text_never_save_and_keep_the_draft(string reply)
    {
        await _h.OnboardAsync();
        await _h.SendAsync("Kurta - 2200");
        Assert.NotNull((await _h.SessionAsync()).Ctx.PendingProductJson);

        await _h.SendAsync(reply);

        Assert.Equal(0, await _h.ProductCountAsync("Kurta"));
        Assert.NotNull((await _h.SessionAsync()).Ctx.PendingProductJson);
    }

    [AcceptanceFact]
    public async Task Product_a_late_yes_saves_nothing()
    {
        await _h.OnboardAsync();
        await _h.SendAsync("Kurta - 2200");
        _h.Clock.Advance(DraftConfirmation.Window + TimeSpan.FromSeconds(1));

        await _h.SendAsync("yes");

        Assert.Equal(0, await _h.ProductCountAsync("Kurta"));
    }

    [AcceptanceFact]
    public async Task Product_a_failed_success_reply_does_not_double_the_stock_on_a_retry()
    {
        await _h.OnboardAsync();
        await _h.SendAsync("Kurta - 2200, stock 5");
        _h.FailNextSendWhen = text => text.Contains("Kurta") && !text.Contains("Save");

        var failure = await Record.ExceptionAsync(() => _h.SendAsync("yes"));
        Assert.IsType<HttpRequestException>(failure); // the injected send failure really happened...
        Assert.Equal(1, await _h.ProductCountAsync("Kurta")); // ...after the product was already committed
        await _h.SendAsync("yes");

        using var db = _h.NewDb();
        var kurta = await db.Products.SingleAsync(p => p.Name == "Kurta");
        Assert.Equal(5, kurta.StockQty);
    }

    // ---------------------------------------------------------------- cancel

    [Theory]
    [InlineData("ok")]
    [InlineData("theek hai")]
    [InlineData("kal mausam kaisa hai")]
    public async Task Cancel_unresolved_replies_keep_the_question_and_cancel_nothing(string reply)
    {
        await _h.OnboardAsync();
        await _h.SaveOrderAsync();
        await _h.SendAsync("cancel order 1");

        await _h.SendAsync(reply);

        using (var db = _h.NewDb()) Assert.Equal(OrderStatus.Pending, (await db.Orders.SingleAsync()).Status);
        Assert.Equal(ConversationState.AwaitingCancelConfirmation, (await _h.SessionAsync()).State); // an unrelated message is not a silent NO

        await _h.SendAsync("yes"); // the preserved question is still answerable
        using (var db = _h.NewDb()) Assert.Equal(OrderStatus.Cancelled, (await db.Orders.SingleAsync()).Status);
    }

    [Fact]
    public async Task Cancel_a_second_unclear_reply_closes_the_question()
    {
        await _h.OnboardAsync();
        await _h.SaveOrderAsync();
        await _h.SendAsync("cancel order 1");

        await _h.SendAsync("ok");
        await _h.SendAsync("ok");

        Assert.Equal(ConversationState.Idle, (await _h.SessionAsync()).State);
        using var db = _h.NewDb();
        Assert.Equal(OrderStatus.Pending, (await db.Orders.SingleAsync()).Status);
    }

    [AcceptanceFact]
    public async Task Cancel_a_late_yes_after_ten_minutes_cancels_nothing()
    {
        await _h.OnboardAsync();
        await _h.SaveOrderAsync();
        await _h.SendAsync("cancel order 1");
        _h.Clock.Advance(Window + TimeSpan.FromSeconds(1));

        await _h.SendAsync("yes");

        using var db = _h.NewDb();
        Assert.Equal(OrderStatus.Pending, (await db.Orders.SingleAsync()).Status);
    }

    // ---------------------------------------------------------------- bulk status

    [Fact]
    public async Task Bulk_ship_does_not_move_an_order_that_changed_after_the_preview()
    {
        await _h.OnboardAsync();
        await _h.SaveOrderAsync(1);
        await _h.SaveOrderAsync(2); // a different quantity, so it is not caught by the duplicate-order question
        using (var seeded = _h.NewDb()) Assert.Equal(2, await seeded.Orders.CountAsync());
        await _h.SendAsync("mark all pending as shipped");
        using (var db = _h.NewDb()) // another channel (dashboard / client API) delivers order 2 between the preview and the YES
        {
            var second = await db.Orders.SingleAsync(o => o.Id == 2);
            second.Status = OrderStatus.Delivered;
            await db.SaveChangesAsync();
        }

        await _h.SendAsync("yes");

        using var check = _h.NewDb();
        Assert.Equal(OrderStatus.Delivered, (await check.Orders.SingleAsync(o => o.Id == 2)).Status);
    }

    [AcceptanceFact]
    public async Task Bulk_a_late_yes_applies_nothing()
    {
        await _h.OnboardAsync();
        await _h.SaveOrderAsync();
        await _h.SendAsync("mark all pending as shipped");
        _h.Clock.Advance(DraftConfirmation.Window + TimeSpan.FromSeconds(1));

        await _h.SendAsync("yes");

        using var db = _h.NewDb();
        Assert.Equal(OrderStatus.Pending, (await db.Orders.SingleAsync()).Status);
    }

    // ---------------------------------------------------------------- corrupt state

    [Fact]
    public async Task Corrupt_context_json_does_not_poison_the_session()
    {
        await _h.OnboardAsync();
        using (var db = _h.NewDb())
        {
            (await db.Sessions.SingleAsync()).ContextJson = "{ this is not json";
            await db.SaveChangesAsync();
        }
        _h.ClearSent();

        var failure = await Record.ExceptionAsync(() => _h.SendAsync("yes"));

        Assert.Null(failure);           // handled, not thrown at the worker
        Assert.NotEmpty(_h.Sent);       // the merchant is told something happened
        Assert.Equal(0, await _h.OrderCountAsync());

        await _h.SendAsync("ORDER Shirt 1"); // and the next message works
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await _h.SessionAsync()).State);
    }
}

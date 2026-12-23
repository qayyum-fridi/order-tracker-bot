using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests.Confirmation;

// Features:MvpOnly: broadcast, bulk ship, receipt-screenshot payment and the tapped price write are cut.
public class MvpCutRiskyFlowTests : IDisposable
{
    private readonly ConfirmationHarness _h = new();

    public void Dispose() => _h.Dispose();

    private bool Said(string text) => _h.Sent.Contains(text);

    [Fact]
    public async Task Broadcast_is_refused_and_sends_nothing()
    {
        _h.Features.MvpOnly = true;
        await _h.OnboardAsync();
        await _h.SaveOrderAsync();
        _h.ClearSent();

        await _h.SendAsync("sab customers ko batao: naya stock aaya");

        Assert.True(Said(MessageTemplates.Get("mvp.001")));
        Assert.Equal(ConversationState.Idle, (await _h.SessionAsync()).State);
    }

    [Fact]
    public async Task Broadcast_question_left_from_before_the_cut_sends_nothing()
    {
        await _h.OnboardAsync();
        await _h.SaveOrderAsync();
        await _h.SendAsync("sab customers ko batao: naya stock aaya");
        await _h.SendAsync("WhatsApp");
        _h.Features.MvpOnly = true;

        await _h.SendAsync("1");

        HighRisk.VerifyTemplateSends(_h, Times.Never());
        Assert.Equal(ConversationState.Idle, (await _h.SessionAsync()).State);
    }

    [Fact]
    public async Task Bulk_ship_is_refused_also_for_a_question_left_open()
    {
        await _h.OnboardAsync();
        await _h.SaveOrderAsync();
        await _h.SendAsync("mark all pending as shipped");
        _h.Features.MvpOnly = true;

        await _h.SendAsync("yes");
        await _h.SendAsync("mark all pending as shipped");

        Assert.Equal(ConversationState.Idle, (await _h.SessionAsync()).State);
        using var db = _h.NewDb();
        Assert.Equal(OrderStatus.Pending, (await db.Orders.SingleAsync()).Status);
    }

    [Fact]
    public async Task Receipt_screenshot_marks_nothing_paid()
    {
        _h.Features.MvpOnly = true;

        await HighRisk.SendReceiptAsync(_h, 500m);
        await _h.SendAsync("Order #1 - Sara");

        Assert.True(Said(MessageTemplates.Get("receipt.off")));
        using var db = _h.NewDb();
        Assert.NotEqual(PaymentStatus.Paid, (await db.Orders.SingleAsync()).PaymentStatus);
    }

    [Fact]
    public async Task Tapped_price_row_does_not_turn_a_bare_number_into_a_price()
    {
        _h.Features.MvpOnly = true;
        await _h.OnboardAsync();
        int id;
        using (var db = _h.NewDb()) id = (await db.Products.SingleAsync(p => p.Name == "Shirt")).Id;

        await _h.SendAsync(ConversationEngine.PriceRowPrefix + id);
        await _h.SendAsync("3000");

        Assert.Equal(1800m, await HighRisk.ShirtPriceAsync(_h));
    }
}

// Two crash-audit findings (qa-bug-hunt, 2026-12-04): oversized input must not fail the message.
public class OversizedInputTests : IDisposable
{
    private readonly ConfirmationHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Very_long_shop_name_is_cut_to_the_column_length()
    {
        await _h.SendAsync("start");
        await _h.SendAsync("Roman Urdu");
        await _h.SendAsync("Setup shuru karein");

        await _h.SendAsync(string.Concat(Enumerable.Repeat("Ayesha ", 60)));

        using var db = _h.NewDb();
        var name = (await db.Sellers.SingleAsync()).BusinessName;
        Assert.NotNull(name);
        Assert.InRange(name!.Length, 1, 200);
    }

    [Theory]
    [InlineData("payout 5000 TCS orders 99999999999")]
    [InlineData("payout skip 99999999999")]
    public async Task Oversized_payout_order_number_is_reported_and_saves_nothing(string message)
    {
        await _h.OnboardAsync();
        _h.ClearSent();

        await _h.SendAsync(message);

        Assert.Contains(MessageTemplates.Get("payouts.006", "#99999999999"), _h.Sent);
        using var db = _h.NewDb();
        Assert.Empty(await db.Payouts.ToListAsync());
    }
}

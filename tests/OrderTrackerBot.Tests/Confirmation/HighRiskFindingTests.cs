using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests.Confirmation;

// Evidence for the high-risk findings in docs/confirmation-inventory.md. Opt-in: OTB_CONFIRM_ACCEPT=1.
// Two classes, recorded separately:
//   HighRiskDefectTests - state the TARGET behaviour. A failure reproduces the finding.
//   HighRiskPathTests   - pin what the code does TODAY. A pass only shows the path runs as described.
// AI-read YES and bulk-ship reversal already have target tests in ConfirmationAcceptanceTests.

internal static class HighRisk
{
    private static readonly string BroadcastRequest = "sab customers ko batao: naya stock aaya";

    public static void VerifyTemplateSends(ConfirmationHarness h, Times times) =>
        h.Sender.Verify(s => s.SendTemplateMessageAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), times);

    /// <summary>One saved customer, broadcast asked, channel and audience chosen.</summary>
    public static async Task ChooseBroadcastAudienceAsync(ConfirmationHarness h)
    {
        await h.OnboardAsync();
        await h.SaveOrderAsync();
        h.Sender.Setup(s => s.SendTemplateMessageAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await h.SendAsync(BroadcastRequest);
        await h.SendAsync("WhatsApp");
        Assert.Equal(ConversationState.AwaitingBroadcastAudienceChoice, (await h.SessionAsync()).State);
        VerifyTemplateSends(h, Times.Never());
        await h.SendAsync("1");
    }

    public static async Task<int> TapShirtPriceRowAsync(ConfirmationHarness h)
    {
        await h.OnboardAsync();
        int id;
        using (var db = h.NewDb()) id = (await db.Products.SingleAsync(p => p.Name == "Shirt")).Id;
        await h.SendAsync(ConversationEngine.PriceRowPrefix + id);
        Assert.Equal("price:" + id, (await h.SessionAsync()).Ctx.TapJob);
        return id;
    }

    public static async Task<decimal> ShirtPriceAsync(ConfirmationHarness h)
    {
        using var db = h.NewDb();
        return (await db.Products.SingleAsync(p => p.Name == "Shirt")).Price;
    }

    /// <summary>An unpaid Rs.1,800 order, then a receipt screenshot for <paramref name="amount"/>, then the tap on that order.</summary>
    public static async Task PickOrderForReceiptAsync(ConfirmationHarness h, decimal amount)
    {
        await SendReceiptAsync(h, amount);
        Assert.Equal(ConversationState.AwaitingReceiptOrderChoice, (await h.SessionAsync()).State);
        await h.SendAsync("Order #1 - Sara");
    }

    /// <summary>An unpaid Rs.1,800 order, then a receipt screenshot for <paramref name="amount"/>.</summary>
    public static async Task SendReceiptAsync(ConfirmationHarness h, decimal amount)
    {
        await h.OnboardAsync();
        await h.SaveOrderAsync();
        var media = new Mock<IWhatsAppMediaClient>();
        media.Setup(m => m.DownloadAsync("receipt", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[] { 1 }, "image/jpeg"));
        h.Ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", Receipt = new AiPaymentReceipt { Amount = amount } });
        using (var db = h.NewDb())
        {
            var engine = new ConversationEngine(db, h.Ai.Object, h.Sender.Object, new Mock<IFounderAlertNotifier>().Object,
                media: media.Object, features: h.Features, clock: h.Clock);
            await engine.HandleImageMessageAsync(ConfirmationHarness.Phone, "receipt", null, default);
        }
    }

    /// <summary>Two near-identical orders with confirm buttons on, so the duplicate question is open.</summary>
    public static async Task OpenDuplicateQuestionAsync(ConfirmationHarness h)
    {
        h.Features.ConfirmButtons = true;
        await h.OnboardAsync();
        await h.SendAsync("ORDER Shirt 1");
        await h.SendAsync("yes");
        h.ClearSent();
        await h.SendAsync("ORDER Shirt 1");
        Assert.Equal(ConversationState.AwaitingDuplicateOrderConfirmation, (await h.SessionAsync()).State);
        Assert.Equal(new[] { "Yes", "No" }, h.ButtonSets.Last());
    }
}

/// <summary>Target behaviour. A failure here reproduces a finding.</summary>
public class HighRiskDefectTests : IDisposable
{
    private readonly ConfirmationHarness _h = new();

    public void Dispose() => _h.Dispose();

    [AcceptanceFact]
    public async Task Broadcast_choosing_the_audience_sends_nothing_before_a_final_yes()
    {
        await HighRisk.ChooseBroadcastAudienceAsync(_h);

        HighRisk.VerifyTemplateSends(_h, Times.Never());
    }

    [AcceptanceTheory]
    [InlineData(0)]
    [InlineData(48)]
    public async Task Tapped_price_a_number_alone_does_not_change_the_price(int hoursLater)
    {
        await HighRisk.TapShirtPriceRowAsync(_h);
        _h.Clock.Advance(TimeSpan.FromHours(hoursLater));

        await _h.SendAsync("3000");

        Assert.Equal(1800m, await HighRisk.ShirtPriceAsync(_h));
    }

    [AcceptanceFact]
    public async Task Receipt_for_less_than_the_balance_does_not_mark_the_order_paid()
    {
        await HighRisk.PickOrderForReceiptAsync(_h, 500m);

        using var db = _h.NewDb();
        Assert.NotEqual(PaymentStatus.Paid, (await db.Orders.SingleAsync()).PaymentStatus);
    }

    [AcceptanceFact]
    public async Task Duplicate_question_accepts_its_own_yes_button()
    {
        await HighRisk.OpenDuplicateQuestionAsync(_h);

        await _h.SendAsync("Yes");

        Assert.Equal(2, await _h.OrderCountAsync());
    }

    [AcceptanceFact]
    public async Task Duplicate_question_accepts_its_own_no_button()
    {
        await HighRisk.OpenDuplicateQuestionAsync(_h);

        await _h.SendAsync("No");

        Assert.Equal(ConversationState.Idle, (await _h.SessionAsync()).State);
        Assert.Equal(1, await _h.OrderCountAsync());
    }
}

/// <summary>Current behaviour. A pass confirms the path; it does not say the behaviour is right or wrong.</summary>
public class HighRiskPathTests : IDisposable
{
    private readonly ConfirmationHarness _h = new();

    public void Dispose() => _h.Dispose();

    [AcceptanceFact]
    public async Task Today_broadcast_sends_on_the_audience_number()
    {
        await HighRisk.ChooseBroadcastAudienceAsync(_h);

        HighRisk.VerifyTemplateSends(_h, Times.Once());
        Assert.Equal(ConversationState.Idle, (await _h.SessionAsync()).State);
    }

    [AcceptanceFact]
    public async Task Today_a_number_two_days_after_the_price_tap_writes_the_price_without_an_action_log()
    {
        await HighRisk.TapShirtPriceRowAsync(_h);
        int logsBefore;
        using (var db = _h.NewDb()) logsBefore = await db.ActionLogs.CountAsync();
        _h.Clock.Advance(TimeSpan.FromHours(48));

        await _h.SendAsync("3000");

        Assert.Equal(3000m, await HighRisk.ShirtPriceAsync(_h));
        using var check = _h.NewDb();
        Assert.Equal(logsBefore, await check.ActionLogs.CountAsync());
    }

    [AcceptanceFact]
    public async Task Today_a_500_receipt_marks_an_1800_order_paid()
    {
        await HighRisk.PickOrderForReceiptAsync(_h, 500m);

        using var db = _h.NewDb();
        var order = await db.Orders.SingleAsync();
        Assert.Equal(1800m, order.Total);
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
    }

    [AcceptanceFact]
    public async Task Today_the_duplicate_question_rejects_yes_and_accepts_1()
    {
        await HighRisk.OpenDuplicateQuestionAsync(_h);

        await _h.SendAsync("Yes");
        Assert.Equal(1, await _h.OrderCountAsync());
        Assert.Equal(ConversationState.AwaitingDuplicateOrderConfirmation, (await _h.SessionAsync()).State);

        await _h.SendAsync("1");
        Assert.Equal(2, await _h.OrderCountAsync());
    }

    [AcceptanceFact]
    public async Task Today_an_ai_read_yes_saves_the_order_draft()
    {
        _h.Features.DynamicAnswers = true;
        _h.Ai.Setup(a => a.ReadYesNoWithQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiYesNoReading { Answer = "yes", Quote = "haan" });
        await _h.OnboardAsync();
        await _h.SendAsync("ORDER Shirt 2");

        await _h.SendAsync("haan bhai kar do");

        Assert.Equal(1, await _h.OrderCountAsync());
    }

    [AcceptanceFact]
    public async Task Today_bulk_ship_moves_an_order_delivered_after_the_preview_back_to_shipped()
    {
        await _h.OnboardAsync();
        await _h.SaveOrderAsync(1);
        await _h.SaveOrderAsync(2);
        await _h.SendAsync("mark all pending as shipped");
        using (var db = _h.NewDb()) // changed outside this chat turn
        {
            (await db.Orders.SingleAsync(o => o.Id == 2)).Status = OrderStatus.Delivered;
            await db.SaveChangesAsync();
        }

        await _h.SendAsync("yes");

        using var check = _h.NewDb();
        Assert.Equal(OrderStatus.Shipped, (await check.Orders.SingleAsync(o => o.Id == 2)).Status);
    }
}

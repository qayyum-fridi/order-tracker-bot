using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests.Confirmation;

// A late YES writes nothing: a waiting product and a bulk status question expire like an order draft does.
public class PendingExpiryTests : IDisposable
{
    private readonly ConfirmationHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static readonly TimeSpan Late = DraftConfirmation.Window + TimeSpan.FromSeconds(1);
    private static readonly TimeSpan InTime = DraftConfirmation.Window - TimeSpan.FromSeconds(1);

    [Fact]
    public async Task A_late_yes_does_not_save_a_waiting_product()
    {
        await _h.OnboardAsync();
        await _h.SendAsync("Kurta - 2200");
        _h.Clock.Advance(Late);
        _h.ClearSent();

        await _h.SendAsync("yes");

        Assert.Equal(0, await _h.ProductCountAsync("Kurta"));
        Assert.Contains(_h.Sent, m => m.Contains("Kurta") && m.Contains("save nahi hua"));
    }

    [Fact]
    public async Task A_yes_inside_the_window_saves_the_waiting_product()
    {
        await _h.OnboardAsync();
        await _h.SendAsync("Kurta - 2200");
        _h.Clock.Advance(InTime);

        await _h.SendAsync("yes");

        Assert.Equal(1, await _h.ProductCountAsync("Kurta"));
    }

    [Fact]
    public async Task A_corrected_preview_starts_the_product_clock_again()
    {
        await _h.OnboardAsync();
        await _h.SendAsync("Kurta - 2200");
        _h.Clock.Advance(InTime);
        await _h.SendAsync("price 2500");
        _h.Clock.Advance(InTime);

        await _h.SendAsync("yes");

        Assert.Equal(1, await _h.ProductCountAsync("Kurta"));
    }

    [Theory]
    [InlineData("mark all pending as shipped", OrderStatus.Pending)]
    [InlineData("sab aaj wale delivered", OrderStatus.Shipped)]
    public async Task A_late_yes_applies_no_bulk_status(string ask, OrderStatus before)
    {
        await SaveOrderInStatusAsync(before);
        await _h.SendAsync(ask);
        Assert.Equal(ConversationState.AwaitingBulkStatusConfirmation, (await _h.SessionAsync()).State);
        _h.Clock.Advance(Late);
        _h.ClearSent();

        await _h.SendAsync("yes");

        using var db = _h.NewDb();
        Assert.Equal(before, (await db.Orders.SingleAsync()).Status);
        Assert.Contains(_h.Sent, m => m.Contains("kuch update nahi hua"));
        Assert.Equal(ConversationState.Idle, (await _h.SessionAsync()).State);
    }

    [Theory]
    [InlineData("mark all pending as shipped", OrderStatus.Pending, OrderStatus.Shipped)]
    [InlineData("sab aaj wale delivered", OrderStatus.Shipped, OrderStatus.Delivered)]
    public async Task A_yes_inside_the_window_applies_the_bulk_status(string ask, OrderStatus before, OrderStatus after)
    {
        await SaveOrderInStatusAsync(before);
        await _h.SendAsync(ask);
        _h.Clock.Advance(InTime);

        await _h.SendAsync("yes");

        using var db = _h.NewDb();
        Assert.Equal(after, (await db.Orders.SingleAsync()).Status);
    }

    private async Task SaveOrderInStatusAsync(OrderStatus status)
    {
        await _h.OnboardAsync();
        await _h.SaveOrderAsync();
        if (status != OrderStatus.Shipped) return;
        using var db = _h.NewDb();
        var order = await db.Orders.SingleAsync();
        order.Status = OrderStatus.Shipped;
        order.ShippedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }
}

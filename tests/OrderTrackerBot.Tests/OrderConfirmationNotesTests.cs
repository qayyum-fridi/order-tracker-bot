using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class OrderConfirmationNotesTests
{
    private static PendingOrderData Full() => new()
    {
        CustomerName = "Ayesha", Phone = "03001112222", Address = "House 1, Lahore", PaymentMethodText = "cod",
        Items = { new PendingOrderItemData { ProductName = "Shirt", Quantity = 2, UnitPrice = 1000 } },
    };

    [Fact]
    public void AFullySpecifiedOrder_KeepsTheCardClean() => Assert.Empty(ConversationEngine.ReviewNoteLines(Full()));

    [Fact]
    public void Assumed_Ignored_AndSkipped_AreEachShownOnlyWhenTheyApply()
    {
        var order = Full();
        order.PaymentMethodText = null;
        order.Address = null;
        order.Assumed.Add("\"suit\" -> 3 Piece Lawn Suit");
        order.Ignored.Add("\"ek\" -> badal kar \"do shirt\" kiya");

        var text = string.Join("\n", ConversationEngine.ReviewNoteLines(order));

        Assert.Contains("💡 Farz kiya (Assumed):\n• \"suit\" -> 3 Piece Lawn Suit\n• Payment: COD farz ki", text);
        Assert.Contains("🚫 Nazar-andaz kiya (Ignored):\n• \"ek\" -> badal kar \"do shirt\" kiya", text);
        Assert.Contains("⏭️ Chhor diya (Skipped):\n• Address nahi diya gaya — skip kiya", text);
    }

    [Fact]
    public void OnlyTheSectionsWithSomethingToSay_Appear()
    {
        var order = Full();
        order.Address = null;

        var text = string.Join("\n", ConversationEngine.ReviewNoteLines(order));

        Assert.Contains("Chhor diya", text);
        Assert.DoesNotContain("Farz kiya", text);
        Assert.DoesNotContain("Nazar-andaz", text);
    }

    [Fact]
    public void ACounterSale_IsNotToldItSkippedAnAddress()
    {
        var sale = Full();
        sale.PaidInFull = true;
        sale.Address = null;
        sale.PaymentMethodText = null;

        Assert.Empty(ConversationEngine.ReviewNoteLines(sale));
    }
}

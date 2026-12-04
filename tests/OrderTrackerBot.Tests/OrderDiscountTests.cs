using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

// "discount 200" / "discount 10%" inside "edit order".
public class OrderDiscountTests
{
    [Theory]
    [InlineData("discount 200", 200, null)]
    [InlineData("discount 10%", 10, "%")]
    [InlineData("riayat 5 feesad", 5, "%")]
    public void Edit_instruction_reads_a_discount(string text, int amount, string? percent)
    {
        Assert.True(CommandParser.TryParseOrderEdit(text, out var change));
        Assert.Equal(("discount", (decimal?)amount, percent), (change.Kind, change.Amount, change.Text));
    }
}

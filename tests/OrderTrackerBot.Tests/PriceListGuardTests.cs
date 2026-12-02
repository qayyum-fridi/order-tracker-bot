using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

// An unlabelled picture is offered as a price list only when its rows have different names: a cash-book page read as
// "چائے" on every row (the reader cannot read handwritten names) must not be shown for YES.
public class PriceListGuardTests
{
    private static AiPictureReading Reading(params (string Name, decimal Price)[] rows) =>
        new() { Products = rows.Select(r => new AiPictureProduct { Name = r.Name, Price = r.Price }).ToList() };

    [Fact]
    public void One_name_repeated_on_every_row_is_not_a_price_list()
    {
        var ledger = Reading(Enumerable.Range(1, 20).Select(i => ("چائے", (decimal)(i * 10))).ToArray());

        Assert.False(ConversationEngine.IsRealPriceList(ledger));
    }

    [Fact]
    public void A_menu_with_different_names_is_a_price_list()
    {
        var menu = Reading(("Chai", 50), ("Paratha", 80), ("Lassi", 120), ("Biryani", 350));

        Assert.True(ConversationEngine.IsRealPriceList(menu));
    }

    [Fact]
    public void Serial_numbers_read_as_names_are_not_a_price_list()
    {
        var numbered = Reading(Enumerable.Range(1, 60).Select(i => ($"آئٹم {i}", (decimal)(i * 10 + 20))).ToArray());
        var ordinals = Reading(("پہلا", 100), ("دوسرا", 200), ("تیسرا", 300), ("چوتھا", 400), ("پانچواں", 500), ("Chai", 30));
        var bare = Reading(("1", 10), ("2", 20), ("3", 30), ("4", 40));

        Assert.False(ConversationEngine.IsRealPriceList(numbered));
        Assert.False(ConversationEngine.IsRealPriceList(ordinals));
        Assert.False(ConversationEngine.IsRealPriceList(bare));
    }

    [Fact]
    public void No_reading_or_no_rows_is_not_a_price_list()
    {
        Assert.False(ConversationEngine.IsRealPriceList(null));
        Assert.False(ConversationEngine.IsRealPriceList(new AiPictureReading()));
    }
}

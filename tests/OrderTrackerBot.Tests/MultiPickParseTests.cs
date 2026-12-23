using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class MultiPickParseTests
{
    [Fact]
    public void Parses_list_with_pieces()
    {
        var r = ConversationEngine.TryParseMultiPick("1, 3x10 5", 9);
        Assert.Equal(new[] { (0, 1), (2, 10), (4, 1) }, r!);
    }

    [Theory]
    [InlineData("3")]        // a lone number stays a quantity
    [InlineData("1, 12")]    // beyond the shown page
    [InlineData("1, lawn")]
    [InlineData("0x2")]
    public void Rejects_others(string text) => Assert.Null(ConversationEngine.TryParseMultiPick(text, 9));

    [Fact]
    public void Single_with_x_is_a_pick() => Assert.Equal(new[] { (2, 50) }, ConversationEngine.TryParseMultiPick("3x50", 9)!);
}

public class MarkPaidPickParseTests
{
    private static readonly int[] Offered = { 11, 12, 13 };

    [Fact] public void Numbers_map_to_order_ids() => Assert.Equal(new[] { 11, 13 }, ConversationEngine.TryParseMarkPaidPick("1 3", 1, Offered)!);
    [Fact] public void Second_page_numbering() => Assert.Equal(new[] { 12, 11 }, ConversationEngine.TryParseMarkPaidPick("5, 4", 4, Offered)!);
    [Fact] public void Sab_is_all() => Assert.Equal(Offered, ConversationEngine.TryParseMarkPaidPick("sab", 1, Offered)!);

    [Theory]
    [InlineData("2")]      // a lone number is not a pick
    [InlineData("1 1")]
    [InlineData("1 9")]
    [InlineData("1 lawn")]
    public void Rejects_others(string text) => Assert.Null(ConversationEngine.TryParseMarkPaidPick(text, 1, Offered));
}

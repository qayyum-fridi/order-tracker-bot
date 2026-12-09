using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class MultiPickParseTests
{
    [Fact]
    public void Parses_list_with_pieces()
    {
        var r = ConversationEngine.TryParseMultiPick("1, 3x10 5", 9);
        Assert.Equal(new[] { (0, 1), (2, 10), (4, 1) }, r);
    }

    [Theory]
    [InlineData("3")]        // a lone number stays a quantity
    [InlineData("1, 12")]    // beyond the shown page
    [InlineData("1, lawn")]
    [InlineData("0x2")]
    public void Rejects_others(string text) => Assert.Null(ConversationEngine.TryParseMultiPick(text, 9));

    [Fact]
    public void Single_with_x_is_a_pick() => Assert.Equal(new[] { (2, 50) }, ConversationEngine.TryParseMultiPick("3x50", 9));
}

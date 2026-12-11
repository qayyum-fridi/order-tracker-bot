using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class ProductButtonLabelTests
{
    private static string Button(string name, string price, int max = 20)
    {
        var title = name + " " + price;
        return title.Length <= max ? title : title[..(max - 1)] + "…";
    }

    [Fact]
    public void SharedPrefix_IsStripped_SoEachButtonShowsItsOwnWords()
    {
        var labels = new[]
        {
            "3 PIECE - EMBROIDERED PREMIUM KHADDAR SUIT",
            "3 Piece - Embroidered Light Khaddar Suit",
            "3 Piece - Embroidered Lawn Suit"
        };

        var names = ConversationEngine.DistinctiveNames(labels);

        Assert.Equal(new[] { "PREMIUM KHADDAR SUIT", "Light Khaddar Suit", "Lawn Suit" }, names);
        var titles = names.Select(n => Button(n, "Rs.3500", 20)).ToList();
        Assert.Equal(titles.Distinct().Count(), titles.Count);
    }

    [Fact]
    public void SingleLabel_IsNotStripped()
    {
        var names = ConversationEngine.DistinctiveNames(new[] { "3 Piece - Embroidered Lawn Suit" });

        Assert.Equal("3 Piece - Embroidered Lawn Suit", names[0]);
    }

    [Fact]
    public void Prefix_NeverConsumesAWholeLabel()
    {
        // "Lawn Suit" is a prefix of "Lawn Suit Premium": the short one would be left empty, so it keeps its full name.
        var names = ConversationEngine.DistinctiveNames(new[] { "Lawn Suit", "Lawn Suit Premium" });

        Assert.Equal("Lawn Suit", names[0]);
        Assert.Equal("Premium", names[1]);
    }
}

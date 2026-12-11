using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class SuggestionDedupeAndNewlineTests
{
    [Fact]
    public void OrderForCustomer_And_CustomerKaOrder_ShareOneSuggestionKey()
    {
        var form = CommandParser.TryParse("order for Ali");
        var possessive = CommandParser.TryParse("Ali ka order");

        Assert.NotNull(form);
        Assert.NotNull(possessive);
        Assert.Equal(ConversationEngine.SuggestionKey(form!), ConversationEngine.SuggestionKey(possessive!));
    }

    [Fact]
    public void DifferentCustomers_KeepSeparateSuggestionKeys()
    {
        var ali = CommandParser.TryParse("order for Ali");
        var sara = CommandParser.TryParse("Sara ka order");

        Assert.NotEqual(ConversationEngine.SuggestionKey(ali!), ConversationEngine.SuggestionKey(sara!));
    }

    [Fact]
    public void EscapedNewlines_BecomeLineBreaks_SoEachOrderLineSplits()
    {
        const string text = @"Ayesha 2 suit 03001111111\nBilal 1 shirt 03002222222\nSara 1 stole 03003333333";

        var lines = InputTextNormalizer.Normalize(text).Split('\n');

        Assert.Equal(3, lines.Length);
        Assert.StartsWith("Ayesha", lines[0]);
        Assert.StartsWith("Bilal", lines[1]);
        Assert.StartsWith("Sara", lines[2]);
    }
}

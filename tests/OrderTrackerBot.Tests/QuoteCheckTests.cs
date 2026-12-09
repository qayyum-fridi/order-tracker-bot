using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class QuoteCheckTests
{
    [Theory]
    [InlineData("joote bechta hoon", "joote bechta hoon main", true)]
    [InlineData("Joote  Bechta", "main JOOTE, bechta hoon", true)]
    [InlineData("no", "nahi no thanks", true)]
    [InlineData("haan", "haan kar do", true)]
    [InlineData("ki", "kiryana ki dukaan", true)]
    [InlineData("ki", "kiryana dukaan", false)]
    [InlineData("kiry", "kiryana dukaan", false)]
    [InlineData("hoon main", "bechta hoon, main joote", true)]
    [InlineData("tahoon", "bechta hoon", false)]
    [InlineData("a", "a b", false)]
    [InlineData("", "anything", false)]
    [InlineData(null, "anything", false)]
    public void Quote_MustBeWholeWordsOfTheMessage(string? quote, string message, bool expected) =>
        Assert.Equal(expected, ConversationEngine.QuoteIsInMessage(quote, message));
}

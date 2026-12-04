using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

// Which messages keep the fast path and which go to the understanding call (ConversationEngine.TryModelFirstAsync).
public class ExactCommandRoutingTests
{
    [Theory]
    [InlineData("customer Ali ko do shawl bhej do")]
    [InlineData("customer naraz hai usko paise wapas dene hain")]
    [InlineData("bill Sara ko mat bhejna")]
    [InlineData("expense nahi, Ali ne paise diye 500")]
    [InlineData("search karke batao Karachi wale bhai")]
    public void Sentence_caught_by_a_broad_rule_goes_to_the_model(string message) =>
        Assert.False(ConversationEngine.IsExactCommand(message));

    [Theory]
    [InlineData("orders today")]
    [InlineData("mark 3 shipped")]
    [InlineData("customer Sara Khan")]
    [InlineData("customer 3")]
    [InlineData("receipt 12")]
    [InlineData("bill Sara Khan")]
    [InlineData("expense 500 petrol")]
    [InlineData("expense 15000 dukan ka mahana kiraya")]
    [InlineData("kharcha rickshaw 400")]
    [InlineData("search lawn suit")]
    [InlineData("catalog search red lawn suit 3 piece")]
    public void Exact_command_keeps_the_fast_path(string message) =>
        Assert.True(ConversationEngine.IsExactCommand(message));
}

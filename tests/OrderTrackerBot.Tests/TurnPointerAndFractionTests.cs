using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

public class TurnPointerAndFractionTests
{
    [Theory]
    [InlineData("stole sarhay chay sau, tees adad", 650)]
    [InlineData("sawa teen hazar", 3250)]
    [InlineData("dhai sau", 250)]
    public void Fraction_amounts_are_worked_out(string text, long value) =>
        Assert.Equal(value, Assert.Single(SpokenNumbers.FractionAmounts(text)).Value);

    [Fact]
    public void Plain_amounts_get_no_fraction_hint() => Assert.Empty(SpokenNumbers.FractionAmounts("teen hazar paanch sau"));

    [Theory]
    [InlineData("us", "order #3; customer Sara Khan, 03001234567", "Sara Khan")]
    [InlineData("uska", null, null)]
    [InlineData("Ayesha", "order #3; customer Sara Khan", "Ayesha")]
    public void A_pointing_word_is_never_the_customer_name(string said, string? last, string? expected)
    {
        var action = OpenAiTurnInterpreter.Parse($$"""{"actions":[{"action":"edit_customer","customer_name":"{{said}}"}]}""", last);
        Assert.Equal(expected, action!.CustomerName);
    }
}

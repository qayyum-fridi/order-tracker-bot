using System.Linq;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>A queued action that a YES already confirmed is not re-checked against its old message for unquoted amounts.</summary>
public class UnquotedConfirmedTests
{
    private static TurnAction OrderWithPrice(decimal price) => new()
    {
        Action = TurnAction.CreateOrder,
        Orders = new()
        {
            new AiOrderDraft
            {
                Items = new() { new AiOrderItemDraft { ProductName = "Embellished Kaftan", StatedUnitPrice = price } }
            }
        }
    };

    [Fact]
    public void Unconfirmed_price_not_in_the_words_is_reported()
    {
        var texts = ConversationEngine.UnquotedFigureTexts(false, OrderWithPrice(6990m), "Embellished Kaftan order").ToList();
        Assert.Contains("6990", texts);
    }

    [Fact]
    public void Confirmed_action_is_not_rechecked_against_its_old_message()
    {
        var texts = ConversationEngine.UnquotedFigureTexts(true, OrderWithPrice(6990m), "Embellished Kaftan order").ToList();
        Assert.Empty(texts);
    }
}

using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class StrayClarifyTests
{
    private static readonly string[] NoChat = Array.Empty<string>();

    [Fact]
    public void ClarifyBesideARealAction_IsDropped()
    {
        var head = new TurnAction { Action = TurnAction.EditCustomer, CustomerName = "Sara", Field = "address", Value = "DHA Phase Five" };
        head.Also.Add(new TurnAction { Action = TurnAction.Clarify, Question = "Kya aap Sara ka phone number chahte hain?" });

        var result = ConversationEngine.DropCopiedQuestions(head, NoChat);

        Assert.Equal(TurnAction.EditCustomer, result.Action);
        Assert.Empty(result.Also);
    }

    [Fact]
    public void ALoneClarify_IsKept()
    {
        var head = new TurnAction { Action = TurnAction.Clarify, Question = "Kis customer ka number chahiye?" };
        Assert.Equal(TurnAction.Clarify, ConversationEngine.DropCopiedQuestions(head, NoChat).Action);
    }

    [Fact]
    public void OtherActionsBesideARealAction_AreKept()
    {
        var head = new TurnAction { Action = TurnAction.EditCustomer, CustomerName = "Sara", Field = "city", Value = "Karachi" };
        head.Also.Add(new TurnAction { Action = TurnAction.ShowCustomer, CustomerName = "Sara" });
        Assert.Single(ConversationEngine.DropCopiedQuestions(head, NoChat).Also);
    }
}

using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class MergeOrderActionsTests
{
    [Fact]
    public void HelpFiller_after_a_real_action_is_dropped()
    {
        var first = new TurnAction { Action = TurnAction.ShowCatalog };
        first.Also.Add(new TurnAction { Action = TurnAction.HelpOrChat });
        var actions = ConversationEngine.MergeOrderActions(first);
        Assert.Single(actions);
        Assert.Equal(TurnAction.ShowCatalog, actions[0].Action);
    }

    [Fact]
    public void HelpFiller_first_then_real_action_leaves_the_real_one()
    {
        var real = new TurnAction { Action = TurnAction.ShowCatalog };
        var first = new TurnAction { Action = TurnAction.HelpOrChat };
        first.Also.Add(real);
        Assert.Same(real, Assert.Single(ConversationEngine.MergeOrderActions(first)));
    }

    [Fact]
    public void Lone_help_is_kept() =>
        Assert.Single(ConversationEngine.MergeOrderActions(new TurnAction { Action = TurnAction.HelpOrChat }));
}

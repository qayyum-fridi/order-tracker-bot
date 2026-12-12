using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

// Phase 1 of the AI-first routing: the interpreter reports how a message relates to the open question, and is told whether unsaved work is open.
public class TurnDispositionTests
{
    [Theory]
    [InlineData("switch_or_escape", "switch_or_escape")]
    [InlineData("answer_open_prompt", "answer_open_prompt")]
    [InlineData("negated_no_op", "negated_no_op")]
    [InlineData("nonsense", null)]
    public void Parse_KeepsOnlyAKnownDisposition(string given, string? expected)
    {
        var action = OpenAiTurnInterpreter.Parse($"{{\"action\":\"show_orders\",\"disposition\":\"{given}\"}}");
        Assert.NotNull(action);
        Assert.Equal(expected, action!.Disposition);
    }

    [Fact]
    public void Parse_WithoutADisposition_LeavesItNull()
    {
        var action = OpenAiTurnInterpreter.Parse("{\"action\":\"show_orders\"}");
        Assert.Null(action!.Disposition);
    }

    [Fact]
    public void EveryDisposition_IsInTheClosedList() =>
        Assert.Equal(4, TurnAction.Dispositions.Distinct().Count());

    [Fact]
    public void HasUnsavedWork_IsTrueForADraft_FalseForAPick()
    {
        Assert.True(ConversationEngine.HasUnsavedWork(ConversationState.AwaitingOrderConfirmation, new SessionContextData { PendingOrder = new PendingOrderData() }));
        Assert.False(ConversationEngine.HasUnsavedWork(ConversationState.AwaitingClarificationChoice, new SessionContextData()));
    }
}

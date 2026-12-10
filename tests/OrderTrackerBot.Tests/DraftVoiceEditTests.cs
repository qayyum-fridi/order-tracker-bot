using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// A voice note can edit one line of the order draft awaiting YES ("pehli item ka price 1500" -> "item 1 price 1500"), the same line the typed edit menu takes.
public class DraftVoiceEditTests
{
    private static Seller Waiting(bool withDraft) => new()
    {
        WhatsAppPhoneNumber = "923001234567",
        OnboardingComplete = true,
        Session = new ConversationSession
        {
            State = ConversationState.AwaitingOrderConfirmation,
            ContextJson = new SessionContextData
            {
                PendingOrder = withDraft
                    ? new PendingOrderData { Items = { new PendingOrderItemData { ProductName = "Lawn Suit", Quantity = 2, UnitPrice = 3500 } } }
                    : null
            }.ToJson()
        }
    };

    [Fact]
    public void DraftAwaitingYes_AllowsEditStep()
    {
        var allowed = ConversationEngine.AllowedVoiceActions(Waiting(true), ConversationState.AwaitingOrderConfirmation);
        Assert.Contains("edit_step", allowed);
        Assert.Contains("yes", allowed);
        Assert.Contains("no", allowed);
        Assert.DoesNotContain("command", allowed);
    }

    [Fact]
    public void NoDraft_KeepsTheOldYesNoActions()
    {
        var allowed = ConversationEngine.AllowedVoiceActions(Waiting(false), ConversationState.AwaitingOrderConfirmation);
        Assert.DoesNotContain("edit_step", allowed);
        Assert.Contains("yes", allowed);
    }

    [Theory]
    [InlineData("item 1 price 1500")]
    [InlineData("item 1 rate 1500")]
    [InlineData("item 1 qty 3")]
    [InlineData("item 1 remove")]
    public void DraftItemLine_IsKept_AsEditStep(string line)
    {
        var kept = ConversationEngine.ValidateVoiceSteps(ConversationState.AwaitingOrderConfirmation, Waiting(true), new[] { line }, new[] { "edit_step" });
        Assert.Equal(new[] { line }, kept);
    }

    [Fact]
    public void DraftItemLine_IsDropped_WhenNoDraftWaits()
    {
        var kept = ConversationEngine.ValidateVoiceSteps(ConversationState.AwaitingOrderConfirmation, Waiting(false), new[] { "item 1 price 1500" }, new[] { "edit_step" });
        Assert.Empty(kept);
    }

    [Fact]
    public void DraftItemLine_IsDropped_WhenSentAsCommand()
    {
        var kept = ConversationEngine.ValidateVoiceSteps(ConversationState.AwaitingOrderConfirmation, Waiting(true), new[] { "item 1 price 1500" }, new[] { "command" });
        Assert.Empty(kept);
    }

    [Fact]
    public void OrderEditLine_IsDropped_InConfirmation()
    {
        var kept = ConversationEngine.ValidateVoiceSteps(ConversationState.AwaitingOrderConfirmation, Waiting(true), new[] { "price 1 = 1500" }, new[] { "edit_step" });
        Assert.Empty(kept);
    }
}

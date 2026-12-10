using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// While the bot waits for a value (the buyer's phone or name), a cancel / "no" the seller did not clearly say must never run.
public class FieldEntryGuardTests
{
    private static Seller Waiting(string? field, ConversationState state = ConversationState.AwaitingOrderMissingFields) => new()
    {
        WhatsAppPhoneNumber = "923001234567",
        OnboardingComplete = true,
        Session = new ConversationSession { State = state, ContextJson = new SessionContextData { PendingMissingField = field }.ToJson() }
    };

    [Fact]
    public void PhoneStep_AcceptsSkip_ButNotYesNo()
    {
        var allowed = ConversationEngine.AllowedVoiceActions(Waiting("Phone"), ConversationState.AwaitingOrderMissingFields);
        Assert.Contains("skip", allowed);
        Assert.DoesNotContain("no", allowed);
        Assert.DoesNotContain("yes", allowed);
    }

    [Fact]
    public void NameStep_HasNoSkipAndNoYesNo()
    {
        var allowed = ConversationEngine.AllowedVoiceActions(Waiting("CustomerName"), ConversationState.AwaitingOrderMissingFields);
        Assert.DoesNotContain("skip", allowed);
        Assert.DoesNotContain("no", allowed);
    }

    [Fact]
    public void OtherMissingFields_KeepTheOldActions()
    {
        var allowed = ConversationEngine.AllowedVoiceActions(Waiting("ProductChoice"), ConversationState.AwaitingOrderMissingFields);
        Assert.Contains("no", allowed);
    }

    [Fact]
    public void AnInventedNo_IsDroppedAtThePhoneStep()
    {
        var kept = ConversationEngine.ValidateVoiceSteps(ConversationState.AwaitingOrderMissingFields, Waiting("Phone"), new[] { "no" }, new[] { "no" });
        Assert.Empty(kept);
    }

    [Theory]
    [InlineData("اس کو سکپ کر دے")]
    [InlineData("رہنے دو")]
    [InlineData("chhor do isko")]
    [InlineData("nahi hai abhi")]
    public void UnclearWords_WithANo_AreAQuestionNotACancel(string transcript)
    {
        Assert.True(ConversationEngine.IsUnexplainedCancel(Waiting("Phone"), transcript, new[] { "no" }, new[] { "no" }));
        Assert.True(ConversationEngine.IsUnexplainedCancel(Waiting("Phone"), transcript, new[] { "cancel" }, new[] { "command" }));
    }

    [Theory]
    [InlineData("order cancel kar do")]
    [InlineData("cancel")]
    [InlineData("آرڈر کینسل کر دیں")]
    [InlineData("آرڈر منسوخ کریں")]
    public void ASaidCancel_StillCancels(string transcript)
    {
        Assert.False(ConversationEngine.IsUnexplainedCancel(Waiting("Phone"), transcript, new[] { "cancel" }, new[] { "command" }));
    }

    [Fact]
    public void AtTheDraftConfirmation_AnUnsaidCancel_IsAQuestion()
    {
        var waiting = Waiting(null, ConversationState.AwaitingOrderConfirmation);
        Assert.True(ConversationEngine.IsUnexplainedCancel(waiting, "hmm", new[] { "no" }, new[] { "no" }));
        Assert.False(ConversationEngine.IsUnexplainedCancel(waiting, "order cancel kar do", new[] { "cancel" }, new[] { "command" }));
    }

    [Fact]
    public void OutsideAValueStep_TheGuardDoesNothing()
    {
        Assert.False(ConversationEngine.IsUnexplainedCancel(Waiting("ProductChoice"), "hmm", new[] { "no" }, new[] { "no" }));
    }

    [Fact]
    public void NoCancelStep_IsNeverFlagged()
    {
        Assert.False(ConversationEngine.IsUnexplainedCancel(Waiting("Phone"), "اس کو سکپ کر دے", new[] { "skip" }, new[] { "skip" }));
    }
}

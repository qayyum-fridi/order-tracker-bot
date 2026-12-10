using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// A spoken yes / no inside a longer sentence is left to the model (DraftSafetyTests); only the question types are fixed here.
public class VoiceYesNoTests
{
    [Fact]
    public void ResetQuestion_IsAYesNoQuestionForVoice()
    {
        var seller = new Seller { WhatsAppPhoneNumber = "923001234567", OnboardingComplete = true };
        var allowed = ConversationEngine.AllowedVoiceActions(seller, ConversationState.AwaitingResetConfirmation);
        Assert.Contains("yes", allowed);
        Assert.Contains("no", allowed);
    }
}

// While a yes / no question is open, a refused voice note must offer Yes / No, not unrelated reads.
public class VoiceFallbackTapsTests
{
    private static Seller SellerIn(ConversationState state) => new()
    {
        WhatsAppPhoneNumber = "923001234567",
        OnboardingComplete = true,
        Session = new ConversationSession { State = state }
    };

    [Theory]
    [InlineData(ConversationState.AwaitingResetConfirmation)]
    [InlineData(ConversationState.AwaitingCancelConfirmation)]
    [InlineData(ConversationState.AwaitingDeleteCustomerConfirmation)]
    [InlineData(ConversationState.AwaitingOrderConfirmation)]
    public void WhileAYesNoQuestionIsOpen_TheTapsAreYesAndNo(ConversationState state)
    {
        var taps = ConversationEngine.VoiceFallbackFor(SellerIn(state));
        Assert.Equal(new[] { "Yes", "No" }, taps.Select(t => t.Value));
    }

    // Before setup is done "orders today" / "menu" answer nothing; a tap on them would start the shop-name step.
    [Theory]
    [InlineData(ConversationState.OnboardingLanguage)]
    [InlineData(ConversationState.AwaitingLanguageChoice)]
    public void AtTheLanguageQuestion_TheTapsAreTheLanguages(ConversationState state)
    {
        var taps = ConversationEngine.VoiceFallbackFor(SellerIn(state));
        Assert.Equal(OrderTrackerBot.Application.Formatting.Lang.ButtonLabels, taps.Select(t => t.Value));
    }

    [Fact]
    public void AtTheStartChoice_TheTapsAreSetupAndGuide()
    {
        var taps = ConversationEngine.VoiceFallbackFor(SellerIn(ConversationState.OnboardingStartChoice));
        Assert.Equal(2, taps.Count);
        Assert.DoesNotContain(taps, t => t.Value is "orders today" or "menu");
    }

    [Fact]
    public void WhenNothingIsAsked_TheTapsAreTheSafeReads()
    {
        var taps = ConversationEngine.VoiceFallbackFor(SellerIn(ConversationState.Idle));
        Assert.Equal(new[] { "orders today", "menu" }, taps.Select(t => t.Value));
    }
}

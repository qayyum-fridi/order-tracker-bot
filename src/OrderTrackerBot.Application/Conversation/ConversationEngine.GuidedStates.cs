using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// Open questions that take free text. Each one has a guided refusal: what is open, one example line to type, and a ❌ Cancel button
// (plus the typed "cancel" / "nahi" / "band karo" / "menu" / "help" / "guide" words, handled in TryEscapeQuestionAsync).
public partial class ConversationEngine
{
    /// <summary>The button label the seller taps to leave an open question. Matched in code, like the other tap labels.</summary>
    internal const string GuidedCancelTap = "❌ Cancel";

    /// <summary>Words that leave a guided question and then run the named command (the question itself is dropped first).</summary>
    private static readonly HashSet<string> GuidedCommandWords = new(StringComparer.OrdinalIgnoreCase) { "menu", "main menu", "help", "guide" };

    internal static readonly HashSet<ConversationState> GuidedStates = new()
    {
        ConversationState.AwaitingCustomDateRange, ConversationState.AwaitingGuideStep, ConversationState.AwaitingSupportReplyEdit,
        ConversationState.AwaitingSubscriptionPayment, ConversationState.AwaitingBusinessInfo, ConversationState.AwaitingModelStatusConfirmation,
        ConversationState.AwaitingCustomFieldChoice, ConversationState.AwaitingOrderEdit, ConversationState.AwaitingReceiptDesign,
    };

    /// <summary>The guidance line (what is open) for a guided state; null for every other state.</summary>
    internal static string? GuidedOpenKey(ConversationState state) => state switch
    {
        ConversationState.AwaitingCustomDateRange => "guidance.018",
        ConversationState.AwaitingGuideStep => "guidance.019",
        ConversationState.AwaitingSupportReplyEdit => "guidance.020",
        ConversationState.AwaitingSubscriptionPayment => "guidance.021",
        ConversationState.AwaitingBusinessInfo => "guidance.022",
        ConversationState.AwaitingModelStatusConfirmation => "guidance.023",
        ConversationState.AwaitingCustomFieldChoice => "guidance.024",
        ConversationState.AwaitingOrderEdit => "guidance.025",
        ConversationState.AwaitingReceiptDesign => "guidance.026",
        _ => null,
    };

    /// <summary>One concrete line to type for each guided state.</summary>
    private static string GuidedExampleFor(ConversationState state, Seller seller) => state switch
    {
        ConversationState.AwaitingCustomDateRange => "\"1 January se aaj tak\"",
        ConversationState.AwaitingGuideStep => "\"1\"",
        ConversationState.AwaitingSupportReplyEdit => "\"Jee, aap ka order kal tak pohanch jayega\"",
        ConversationState.AwaitingSubscriptionPayment => "\"PAID\"",
        ConversationState.AwaitingBusinessInfo => "\"Ali Store\"",
        ConversationState.AwaitingModelStatusConfirmation => "\"Haan\" / \"Nahi\"",
        ConversationState.AwaitingCustomFieldChoice => "\"1\"",
        ConversationState.AwaitingOrderEdit => "\"price 1500\"",
        ConversationState.AwaitingReceiptDesign => "\"color blue\"",
        _ => Industry(seller).OrderExample,
    };

    /// <summary>Sends the guided refusal for a state: what is open, what to type, and the ❌ Cancel button. The caller keeps the state open.</summary>
    /// <param name="body">A reply the step already has (its own help text) to show with the Cancel button instead of the composed three parts.</param>
    private async Task SendGuidedRefusalAsync(Seller seller, ConversationState state, CancellationToken ct, string? body = null)
    {
        var open = GuidedOpenKey(state) is { } key ? MessageTemplates.Get(key) : MessageTemplates.Get("guidance.017");
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
            body ?? MessageTemplates.Get("guided.refusal", open, GuidedExampleFor(state, seller)), new[] { GuidedCancelTap }, ct);
    }
}

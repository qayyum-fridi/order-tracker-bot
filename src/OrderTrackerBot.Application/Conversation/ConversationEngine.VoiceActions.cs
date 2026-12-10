using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// A voice note is read by an AI that returns typed steps, each labelled with an action. The AI is only told which actions are valid in the bot's
// current state, and the engine re-checks every step against that list, so a step the seller never could have meant ("done" while adding
// products, "setup" while answering a yes/no) is dropped instead of being run.
public partial class ConversationEngine
{
    private static readonly string[] ActionsAnyAnswer = { "reply", "command", "yes", "no", "choose", "help" };

    /// <summary>"Phone" or "CustomerName" while the bot waits for that free value; null in any other state.</summary>
    internal static string? FieldEntryKind(Seller seller)
    {
        if (seller.Session is not { State: ConversationState.AwaitingOrderMissingFields } session) return null;
        var field = SessionContextData.FromJson(session.ContextJson).PendingMissingField;
        return field is "Phone" or "CustomerName" ? field : null;
    }

    /// <summary>The seller really said "cancel" (not "no", "rehne do" or "stop", which at a value step could mean skip).</summary>
    private static readonly System.Text.RegularExpressions.Regex ExplicitCancel = new(
        @"(?<![\p{L}\p{N}])(?:cancel|kensal|cansal|radd)(?![\p{L}\p{N}])|منسوخ|کینسل|کنسل|رد\s*کر",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly string[] AmbiguousLeaveWords = { "no", "nahi", "nahin", "نہیں" };
    private static readonly string[] AmbiguousLeavePhrases = { "chhoro", "chhodo", "chhod do", "chhor do", "rehne do", "رہنے دو" };

    /// <summary>
    /// "no", "nahi", "rehne do", "chhod do": at a value step (name / phone) these may mean "skip this", so they ask instead of cancelling.
    /// Anything that says "cancel" outright is not ambiguous.
    /// </summary>
    internal static bool IsAmbiguousLeave(string text)
    {
        text = text.Trim().Trim('.', '!', '?', '،', '۔', ' ');
        if (ExplicitCancel.IsMatch(text)) return false;
        return AmbiguousLeaveWords.Any(w => text.Equals(w, StringComparison.OrdinalIgnoreCase))
            || AmbiguousLeavePhrases.Any(p => text.Equals(p, StringComparison.OrdinalIgnoreCase) || text.StartsWith(p + " ", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// While a value (name / phone) is awaited, or anything unsaved is open, a step that cancels or says "no" is run only if the seller
    /// said "cancel" outright, with no negation. Anything else is a doubt, not an abort: true tells the caller to ask instead.
    /// </summary>
    internal static bool IsUnexplainedCancel(Seller seller, string transcript, IReadOnlyList<string> steps, IReadOnlyList<string> actions) =>
        (FieldEntryKind(seller) is not null
         || seller.Session is { State: ConversationState.AwaitingOrderConfirmation or ConversationState.AwaitingMultiOrderConfirmation }
         || seller.Session is { } open && HasUnsavedWork(open.State, SessionContextData.FromJson(open.ContextJson)))
        && !(ExplicitCancel.IsMatch(transcript) && !ActionRisk.SaysNo(transcript))
        && (actions.Any(a => a.Trim().Equals("no", StringComparison.OrdinalIgnoreCase))
            || steps.Any(s => s.Trim().Equals("no", StringComparison.OrdinalIgnoreCase) || CancelWords.Contains(s.Trim())));

    /// <summary>The step kinds the bot accepts for a voice note in this state: reply, command, yes, no, choose, edit_step, done, skip, help.</summary>
    internal static IReadOnlyList<string> AllowedVoiceActions(Seller seller, ConversationState state)
    {
        // An order draft waiting for YES takes item edits ("item 1 price 1500") as edit_step lines, the same lines as the typed edit menu.
        if (state == ConversationState.AwaitingOrderConfirmation && seller.Session is { } session
            && SessionContextData.FromJson(session.ContextJson).PendingOrder is not null)
            return new[] { "yes", "no", "edit_step", "reply", "help" };
        return AllowedVoiceActionsFor(seller, state);
    }

    private static IReadOnlyList<string> AllowedVoiceActionsFor(Seller seller, ConversationState state) => state switch
    {
        ConversationState.Idle when seller.OnboardingComplete => new[] { "command", "reply", "help" },
        ConversationState.Idle => new[] { "reply", "help" },
        ConversationState.OnboardingLanguage or ConversationState.AwaitingLanguageChoice or ConversationState.OnboardingStartChoice
            or ConversationState.OnboardingBusinessName or ConversationState.OnboardingIndustry or ConversationState.OnboardingCatalogSize => new[] { "reply", "choose", "help" },
        ConversationState.OnboardingOptionalDetails => new[] { "reply", "skip", "help" },
        ConversationState.OnboardingAddProduct => new[] { "reply", "done", "skip", "help" },
        ConversationState.AwaitingOrderEdit => new[] { "edit_step", "done", "command", "help" },
        // Asking for a value (the buyer's name or phone): yes / no is not an answer, so a "no" the model invents is dropped, never run as a cancel.
        ConversationState.AwaitingOrderMissingFields when FieldEntryKind(seller) == "Phone" => new[] { "reply", "skip", "command", "help" },
        ConversationState.AwaitingOrderMissingFields when FieldEntryKind(seller) == "CustomerName" => new[] { "reply", "command", "help" },
        ConversationState.AwaitingOrderConfirmation or ConversationState.AwaitingCancelConfirmation or ConversationState.AwaitingBulkStatusConfirmation
            or ConversationState.AwaitingDuplicateOrderConfirmation or ConversationState.AwaitingCodCollectedConfirmation or ConversationState.AwaitingResetConfirmation
            or ConversationState.AwaitingDeleteCustomerConfirmation or ConversationState.AwaitingLoyaltyDiscountConfirmation or ConversationState.AwaitingMultiOrderConfirmation
            or ConversationState.AwaitingSupportReplyConfirmation or ConversationState.AwaitingVoiceConfirmation or ConversationState.AwaitingImportConfirmation => new[] { "yes", "no", "reply", "help" },
        ConversationState.AwaitingClarificationChoice or ConversationState.AwaitingOrderGroupingChoice or ConversationState.AwaitingRuntimeFilterChoice
            or ConversationState.AwaitingBroadcastAudienceChoice or ConversationState.AwaitingBroadcastChannelChoice or ConversationState.AwaitingReceiptOrderChoice
            or ConversationState.AwaitingSupportQueryPick => new[] { "choose", "reply", "help" },
        _ => ActionsAnyAnswer
    };

    /// <summary>
    /// Keeps the steps whose action is valid now and whose text fits the action, and returns them as the text the engine will receive
    /// ("yes", "no", "done", "skip" and bare option numbers are written by the code, not taken from the model). "edit order N" makes
    /// edit_step and done valid for the steps after it, as in "edit order 12" / "price 1 = 1500" / "done".
    /// </summary>
    internal static List<string> ValidateVoiceSteps(ConversationState state, Seller seller, IReadOnlyList<string> steps, IReadOnlyList<string> actions)
    {
        var allowed = AllowedVoiceActions(seller, state);
        var inEdit = state == ConversationState.AwaitingOrderEdit;
        var kept = new List<string>();

        for (var i = 0; i < steps.Count; i++)
        {
            var action = actions[i].Trim().ToLowerInvariant();
            var text = steps[i].Trim();
            // A read-only lookup ("orders today") is valid in every state: setup can show it, and the engine answers it without changing anything.
            var readOnly = action == "command" && CommandParser.TryParse(text) is { } lookup && ReadOnlyVoiceCommands.Contains(lookup.Kind);
            var valid = allowed.Contains(action) || readOnly || (inEdit && action is "edit_step" or "done");
            if (!valid) continue;

            switch (action)
            {
                case "yes" or "no" or "done" or "skip":
                    kept.Add(action);
                    break;
                case "choose":
                    if (System.Text.RegularExpressions.Regex.IsMatch(text, @"^\d{1,2}$")) kept.Add(text);
                    break;
                case "edit_step":
                    // While a draft waits for YES only its item lines ("item 1 price 1500") are edits; otherwise an order edit line ("price 1 = 1500").
                    if (state == ConversationState.AwaitingOrderConfirmation ? DraftItemEdit.IsMatch(text) : CommandParser.TryParseOrderEdit(text, out _))
                        kept.Add(text);
                    break;
                case "command":
                    var command = CommandParser.TryParse(text);
                    if (command is null)
                    {
                        // Not a real command: it is only acceptable as a plain reply (a dictated order, a product line).
                        if (allowed.Contains("reply")) kept.Add(text);
                        break;
                    }
                    inEdit = command.Kind == CommandKind.EditOrder;
                    kept.Add(text);
                    break;
                case "reply" or "help":
                    kept.Add(text);
                    break;
            }
        }
        return kept;
    }
}

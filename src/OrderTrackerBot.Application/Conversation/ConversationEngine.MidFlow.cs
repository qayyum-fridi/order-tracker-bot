using System.Globalization;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// Mid-flow answers. While the bot waits for something, typed text and voice transcripts go to the same understanding call, which says what the
// seller MEANS (provide_field, skip_field, confirm_action, reject_action). The safety rules here act on that meaning and the state, never on words.
public partial class ConversationEngine
{

    // Taps of the "cancel this draft?" question. The engine matches these labels, so they stay in code.
    internal const string CancelDraftTap = "Haan, cancel karein";
    internal const string KeepDraftTap = "Nahi, jari rakhein";
    internal const string SkipDetailTap = "Skip karein";

    /// <summary>States whose answer is taken exactly as written (commands, dates, account numbers, a message to a person): no model value replaces it.</summary>
    private static readonly HashSet<ConversationState> VerbatimStates = new()
    {
        ConversationState.AwaitingSupportReplyEdit, ConversationState.AwaitingOrderEdit, ConversationState.AwaitingReceiptDesign,
        ConversationState.AwaitingBusinessInfo, ConversationState.AwaitingDiscountDetails, ConversationState.AwaitingCustomDateRange,
        ConversationState.AwaitingPaymentMethodInput, ConversationState.AwaitingSubscriptionPayment,
    };

    /// <summary>True while the bot has asked something: a state other than idle, or a product / price question held while idle.</summary>
    private static bool HasOpenPrompt(ConversationState state, SessionContextData ctx) =>
        state != ConversationState.Idle || ctx.PendingProductJson is not null || ctx.PendingNewProductName is not null || ctx.PendingPriceProducts is { Count: > 0 };

    internal static bool IsYesNoPrompt(ConversationState state, SessionContextData ctx) =>
        YesNoVoiceStates.Contains(state) || state == ConversationState.AwaitingModelStatusConfirmation
        || state == ConversationState.Idle && ctx.PendingProductJson is not null;

    internal static bool CanSkip(ConversationState state, SessionContextData ctx) => state switch
    {
        ConversationState.AwaitingOrderMissingFields => ctx.PendingMissingField is "Phone" or "Address",
        ConversationState.OnboardingStartChoice or ConversationState.OnboardingIndustry or ConversationState.OnboardingOptionalDetails
            or ConversationState.OnboardingAddProduct or ConversationState.AwaitingGuideStep or ConversationState.AwaitingCustomFieldChoice
            or ConversationState.AwaitingSupportReplyConfirmation => true,
        _ => false,
    };

    /// <summary>
    /// True when a "no" or "cancel" now would throw away something not saved yet: an order draft (one or several), or, while idle,
    /// a product waiting for Save or for its price.
    /// </summary>
    internal static bool HasUnsavedWork(ConversationState state, SessionContextData ctx) =>
        ctx.PendingOrder is not null || ctx.MultiOrders is { Count: > 0 }
        || state == ConversationState.Idle && (ctx.PendingProductJson is not null || ctx.PendingPriceProducts is { Count: > 0 });

    /// <summary>
    /// The one question asked before a model's reading (the understanding call or an older reader) discards unsaved work. The state is not
    /// changed, so the seller's tap still reaches the step that was open; the very next yes / no is read as that tap (<see cref="DiscardAnswer"/>).
    /// </summary>
    private async Task AskBeforeDiscardAsync(Seller seller, ConversationState state, SessionContextData ctx, CancellationToken ct, string? heard = null)
    {
        var taps = CanSkip(state, ctx) ? new[] { CancelDraftTap, KeepDraftTap, SkipDetailTap } : new[] { CancelDraftTap, KeepDraftTap };
        ctx.DiscardAsked = true;
        var question = MessageTemplates.Get("midflow.cancelask");
        await SendChoicesAsync(seller.WhatsAppPhoneNumber, heard is null ? question : $"{heard}\n\n{question}",
            taps.Select(t => new ChoiceOption(t, t)).ToList(), ct);
    }

    /// <summary>
    /// Takes the open "cancel this draft?" question off the context and returns the tap a yes / no means; null when it was not asked or the
    /// message is something else. Without this a "yes" to "cancel?" reached the order confirmation and saved the order.
    /// </summary>
    private static string? DiscardAnswer(ConversationState state, SessionContextData ctx, string message)
    {
        var asked = ctx.DiscardAsked;
        ctx.DiscardAsked = false;
        if (!asked || !HasUnsavedWork(state, ctx)) return null;
        var text = message.Trim().Trim('.', '!', '?', '،', '۔', ' ');
        return CommandParser.IsAffirmative(text) ? CancelDraftTap : CommandParser.IsNegative(text) ? KeepDraftTap : null;
    }

    /// <summary>The voice rewrite's form of the same question: the caller sends it with <see cref="AskBeforeDiscardAsync"/>.</summary>
    private static TurnDecision DiscardQuestion() => TurnDecision.Clarify(MessageTemplates.Get("midflow.cancelask"));

    private static bool IsDiscardQuestion(TurnDecision decision) =>
        decision.Kind == DecisionKind.Clarify && decision.Message == MessageTemplates.Get("midflow.cancelask");

    /// <summary>What the understanding call is told the bot is waiting for; null when idle with nothing open.</summary>
    private static string? TurnSituation(Seller seller)
    {
        if (seller.Session is not { } open) return null;
        var ctx = SessionContextData.FromJson(open.ContextJson);
        if (HasOpenPrompt(open.State, ctx) || !seller.OnboardingComplete) return DescribeVoiceSituation(seller, ctx);
        return SessionStateContext.From(open.State, ctx).Render() is { Length: > 0 } waiting ? waiting : null;
    }

    /// <summary>
    /// A typed sentence while a question is open goes to the understanding call first. Only a mid-flow answer (or, at a YES / NO step, a new
    /// request to keep for later) is acted on; anything else is left to the step's own handler, unchanged.
    /// </summary>
    private async Task<bool> TryUnderstandTypedAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct) =>
        _features.ModelFirst == "on" && HasOpenPrompt(session.State, ctx) && !VerbatimStates.Contains(session.State) && !IsPlainAnswer(ctx, message)
        && await TryModelFirstAsync(seller, session, ctx, message, ct, parkOnly: true);

    /// <summary>Command syntax, a yes / no word, a number, a phone, a tap or a pasted block: the step's handler reads these without a model.</summary>
    private static bool IsPlainAnswer(SessionContextData ctx, string message)
    {
        var text = message.Trim().Trim('.', '!', '?', '،', '۔', ' ');
        // "edit" is what the Edit button sends: the draft's own handler shows the edit menu, a model must not read it as a refusal.
        return text.Length == 0 || text.Contains('\n') || text.Equals("edit", StringComparison.OrdinalIgnoreCase) || IsExactCommand(message)
            || CommandParser.IsAffirmative(text) || CommandParser.IsNegative(text) || CommandParser.IsAcknowledgement(text)
            || CancelWords.Contains(text) || DoneOrSkip.IsMatch(text) || JustANumber.IsMatch(text) || IsAmbiguousLeave(text)
            || IsPlausiblePhone(JoinSpacedPhones(text)) || Array.IndexOf(ConfirmButtonLabels, text) >= 0
            || CommandParser.TryParseProductLine(text, out ProductLine? _)
            || ctx.PendingMissingField == "Phone" && PhoneLaterWords.IsMatch(text)
            || ctx.ClarificationOptions?.Contains(text, StringComparer.OrdinalIgnoreCase) == true
            || ctx.ClarificationOptions is { } open && VariantReplyPick(open, text) is not null;
    }

    private static bool OpensWithOwnYes(string message) =>
        CommandParser.IsAffirmative(System.Text.RegularExpressions.Regex.Split(message.Trim(), @"[,.!?،۔]|\s+(?:aur|and|اور)\s+")[0]);

    /// <summary>
    /// Runs a mid-flow answer in the step the bot is waiting on, as if the seller had typed the same words there. False = leave the message to the
    /// step's own reading. A required detail is never skipped, a YES only answers a YES / NO question, and an unsaved draft is never dropped
    /// on a model's reading: the seller taps first.
    /// </summary>
    private async Task<bool> RunMidFlowAnswerAsync(Seller seller, ConversationSession session, SessionContextData ctx, TurnAction action,
        string message, bool fromVoice, Func<Task>? beforeRun, CancellationToken ct, bool compound = false)
    {
        var state = session.State;
        string? answer = null;
        if (action.Action == TurnAction.ProvideField)
        {
            answer = action.Value?.Trim() ?? action.OrderId?.ToString(CultureInfo.InvariantCulture) ?? action.Amount?.ToString("0.##", CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(answer) || VerbatimStates.Contains(state)) return false;
            // Typed words are already exact: the model's value only stands in for a number it read out of them, or for a missing order detail.
            if (!fromVoice && !answer.All(char.IsDigit) && state != ConversationState.AwaitingOrderMissingFields) return false;
        }

        if (beforeRun is not null) await beforeRun();
        switch (action.Action)
        {
            case TurnAction.SkipField:
                if (!CanSkip(state, ctx))
                {
                    await ReplyAsync(seller, MessageTemplates.Get("midflow.required", GuidanceFor(state, ctx, seller, _features.Discounts)), ct);
                    return true;
                }
                answer = "skip";
                // A message with a number in it is more than a skip, whatever the model read: a phone is taken as the phone, anything else
                // is asked again. It is not handed to the phone step, which reads words with digits as a new order and drops the draft.
                if (!message.Any(char.IsDigit)) break;
                var phone = ctx.PendingMissingField == "Phone"
                    ? System.Text.RegularExpressions.Regex.Matches(JoinSpacedPhones(message), @"\+?\d{10,13}").Select(m => m.Value).FirstOrDefault(IsPlausiblePhone)
                    : null;
                if (phone is null)
                {
                    await ReplyAsync(seller, MessageTemplates.Get("midflow.numberinskip", GuidanceFor(state, ctx, seller, _features.Discounts)), ct);
                    return true;
                }
                answer = phone;
                break;
            case TurnAction.ConfirmAction:
                if (!IsYesNoPrompt(state, ctx))
                {
                    await ReplyAsync(seller, MessageTemplates.Get("guidance.001", GuidanceFor(state, ctx, seller, _features.Discounts)), ct);
                    return true;
                }
                // A model's reading never saves an order or a product: "ok" keeps the draft and shows it again with its Save button. The one exception is the
                // seller's own yes word, said first, with a further request after it ("haan, aur Sara ka order bhi").
                answer = NeedsExplicitYes(state, ctx) && !(compound && OpensWithOwnYes(message)) ? "ok" : "yes";
                break;
            case TurnAction.RejectAction:
                if (HasUnsavedWork(state, ctx))
                {
                    await AskBeforeDiscardAsync(seller, state, ctx, ct);
                    return true;
                }
                answer = IsYesNoPrompt(state, ctx) ? "no" : "cancel";
                break;
        }

        // A product waiting for Save / Cancel keeps the session Idle: its answer belongs to that screen, not to the idle handler (which would drop it silently).
        if (state == ConversationState.Idle && ctx.PendingProductJson is not null && await TryHandlePendingProductAsync(seller, ctx, answer!, ct)) return true;

        await RouteToStateHandlerAsync(seller, session, ctx, answer!, answer!, ct);
        return true;
    }
}

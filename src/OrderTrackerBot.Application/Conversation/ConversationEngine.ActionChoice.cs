using Microsoft.Extensions.Logging;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// Scored choice: the understanding call also says how sure it is (0 to 10) and what else the message could mean. The choice itself is made by
// ConversationPipeline.SelectAction (Stage 3 candidates, Stage 5a selector). Only a clear Select runs; a close or low or conflicting choice asks
// which one is meant, with taps in plain words and a "Kuch aur" way out.
// A tap runs the model again with that action confirmed (so its fields are filled from the same message), then the action runs through the usual
// handlers, including their own YES for anything that changes money or data. The taps use the pick-question state, so re-showing them while another
// request is parked, and dropping them after 10 minutes, already work (ConversationEngine.Parking.cs).
public partial class ConversationEngine
{
    /// <summary>An alternative below this score (0 to 10) is not worth a tap.</summary>
    private const int ActionMinScore = 3;
    /// <summary>At most this many actions are offered (plus "Kuch aur"), so they stay one-tap buttons.</summary>
    private const int ActionChoiceLimit = 2;
    internal const string ActionNoneLabel = "Kuch aur";

    /// <summary>
    /// The tap for each action, in plain Roman Urdu: at most 20 characters (a button title), never a typed command. The engine matches on these, so they stay in code.
    /// Chat, a question back and "not in scope" have no tap: they are the "Kuch aur" way out.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> ActionLabels = new Dictionary<string, string>
    {
        [TurnAction.CreateOrder] = "Order darj karein",
        [TurnAction.UpdateStatus] = "Status badlein",
        [TurnAction.CancelOrder] = "Cancel karein",
        [TurnAction.ShowOrders] = "Orders dekhein",
        [TurnAction.ShowOrder] = "Ek order dekhein",
        [TurnAction.ShowSummary] = "Hisaab dekhein",
        [TurnAction.AddProduct] = "Naya product",
        [TurnAction.EditProduct] = "Qeemat badlein",
        [TurnAction.AddStock] = "Stock barhayein",
        [TurnAction.ShowCatalog] = "Products dekhein",
        [TurnAction.AddCustomer] = "Naya customer",
        [TurnAction.EditCustomer] = "Customer badlein",
        [TurnAction.EditOrder] = "Order badlein",
        [TurnAction.ExchangeSize] = "Size badlein",
        [TurnAction.CreateCategory] = "Category banayein",
        [TurnAction.ShowCustomer] = "Customer dekhein",
        [TurnAction.DeleteProduct] = "Product hatayein",
        [TurnAction.DeleteCustomer] = "Customer hatayein",
        [TurnAction.RestoreProduct] = "Product restore",
        [TurnAction.RestoreCustomer] = "Customer restore",
        [TurnAction.RecordPayment] = "Raqam mili",
        [TurnAction.CodPending] = "Baqi COD dekhein",
        [TurnAction.RecordPayout] = "Courier payment",
        [TurnAction.SetTracking] = "Tracking number",
        [TurnAction.RecordExpense] = "Kharcha likhein",
        [TurnAction.MonthlyExpense] = "Mahana kharcha",
        [TurnAction.RecordLoss] = "Kharab stock",
        [TurnAction.SetDelivery] = "Delivery charge",
        [TurnAction.SetStock] = "Stock set karein",
        [TurnAction.HowTo] = "Tareeqa dekhein",
        [TurnAction.SendReceipt] = "Receipt bhejein",
        [TurnAction.Undo] = "Undo karein",
    };

    /// <summary>Labels shipped before the wording was polished. A button already in a chat still arrives as one of these, so it must keep reading as a tap.</summary>
    internal static readonly IReadOnlySet<string> LegacyActionLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Order likhna",
        "Order ki halat",
        "Order radd karna",
        "Orders dekhna",
        "Ek order dekhna",
        "Hisaab dekhna",
        "Product jodna",
        "Qeemat badalna",
        "Stock barhana",
        "Products dekhna",
        "Customer jodna",
        "Customer badalna",
        "Order badalna",
        "Size badalna",
        "Category banana",
        "Customer dekhna",
        "Product hatana",
        "Customer hatana",
        "Product wapas",
        "Customer wapas",
        "Paisa mila",
        "COD baqi dekhna",
        "Courier ka paisa",
        "Kharcha likhna",
        "Stock durust karna",
        "Tarika janna",
        "Receipt bhejna",
        "Wapas karna",
    };

    /// <summary>True unless Stage 5a selects the action clearly (see <see cref="CandidateSelector"/>), or it is a complete order (below).</summary>
    internal static bool NeedsActionChoice(TurnAction action, string? message = null)
    {
        if (action.Score is null) return false;
        var selection = ConversationPipeline.SelectAction(action, message);
        return selection.Decision != CandidateDecision.Select && !IsCompleteOrder(action, message, selection);
    }

    /// <summary>Alternatives that change nothing: however close they score, they are no reason to hold back an order draft.</summary>
    private static readonly HashSet<string> ReadOnlyActions = new()
    {
        TurnAction.ShowOrders, TurnAction.ShowOrder, TurnAction.ShowSummary, TurnAction.ShowCatalog, TurnAction.ShowCustomer, TurnAction.CodPending,
        TurnAction.HowTo, TurnAction.Clarify, TurnAction.HelpOrChat, TurnAction.Confused, TurnAction.OutOfScope,
    };

    /// <summary>
    /// A new order whose buyer, items and a phone number taken from the message were all extracted needs no "which one?": the order flow shows its own
    /// preview and saves nothing before Save. It still asks below the clarify floor, on a blocker, and when another write scores close.
    /// </summary>
    private static bool IsCompleteOrder(TurnAction action, string? message, CandidateSelection selection)
    {
        var t = SelectionThresholds.Provisional;
        if (action.Action != TurnAction.CreateOrder || action.Also.Count > 0 || message is null || action.Orders.Count == 0) return false;
        if (selection is not { Decision: CandidateDecision.Clarify, Reason: "close_candidates" or "below_select_score" }) return false;
        if (action.Score / 10.0 < t.ClarifyScore) return false;
        if (action.Alternatives.Any(a => !ReadOnlyActions.Contains(a.Action) && (action.Score!.Value - a.Score) / 10.0 < t.SelectMargin)) return false;

        static string Digits(string? s) => new((s ?? "").Where(char.IsAsciiDigit).ToArray());
        var said = Digits(message);
        return action.Orders.All(o => !string.IsNullOrWhiteSpace(o.CustomerName)
            && Digits(o.Phone) is { Length: >= 10 } phone && said.Contains(phone)
            && o.Items.Count > 0 && o.Items.All(i => i.Quantity > 0));
    }

    /// <summary>
    /// What the bot did with a model answer, for tuning the cut-offs: the action with its score (as 0 to 1) and what happened. Kept in the router-decision log
    /// (intent and number only, never the message or the seller); "mf:" marks it as the model-first path, and outcomes start with "mf_".
    /// </summary>
    private void RecordModelDecision(string action, int? score, string outcome)
    {
        if (score is null) return;
        _db.RouterDecisions.Add(new RouterDecision { IntentId = "mf:" + action, Confidence = score.Value / 10.0, Outcome = outcome });
    }

    /// <summary>
    /// True when the "which one?" taps were sent. False = the action is trusted (or nothing worth offering): the caller carries on as before.
    /// <paramref name="decline"/>: the model is sure the task is not one the bot does, but it scored other actions close; they are offered after the catalog could not place it.
    /// </summary>
    private async Task<bool> TryAskWhichActionAsync(Seller seller, ConversationSession session, SessionContextData ctx, TurnAction action, string message,
        bool fromVoice, Func<Task>? beforeAsk, CancellationToken ct, bool decline = false)
    {
        if (action.Score is null || (!decline && !NeedsActionChoice(action, message))) return false;
        var options = new[] { new ActionGuess(action.Action, action.Score!.Value) }.Concat(action.Alternatives)
            .Where(g => ActionLabels.ContainsKey(g.Action) && (g.Action == action.Action || g.Score >= ActionMinScore))
            .OrderByDescending(g => g.Score).Take(ActionChoiceLimit)
            .Select(g => new ActionChoiceOption { Action = g.Action, Label = ActionLabels[g.Action], Score = g.Score }).ToList();
        if (options.Count == 0) return false;
        options.Add(new ActionChoiceOption { Action = "none", Label = ActionNoneLabel });

        if (beforeAsk is not null) await beforeAsk();
        ctx.ActionChoice = new ActionChoiceData { Message = message, FromVoice = fromVoice, Options = options };
        ctx.ClarificationOptions = options.Select(o => o.Label).ToList();
        ctx.ClarifiedText = null;
        ctx.GuidedTurn = null;
        SetState(session, ConversationState.AwaitingClarificationChoice);
        // Scores only, never the message text (it holds names and amounts).
        _logger?.LogInformation("ModelFirst: not sure (score {Score}, first {Action}), asked which of {Count} actions was meant", action.Score, action.Action, options.Count - 1);
        RecordModelDecision(action.Action, action.Score, decline ? "mf_decline" : "mf_ask");
        await SendChoicesAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get(decline ? "model-first.decline" : "model-first.pick"),
            ctx.ClarificationOptions.Select(l => new ChoiceOption(l, l)).ToList(), ct);
        return true;
    }

    /// <summary>The seller's answer to the "which one?" taps. True when this was such a question (it is answered here).</summary>
    private async Task<bool> TryHandleActionChoiceAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        if (ctx.ActionChoice is not { } choice) return false;
        var text = message.Trim();
        var index = int.TryParse(text, out var number) && number >= 1 && number <= choice.Options.Count
            ? number - 1
            : choice.Options.FindIndex(o => string.Equals(o.Label, text, StringComparison.OrdinalIgnoreCase));
        ctx.ActionChoice = null;
        ctx.ClarificationOptions = null;
        ctx.ClarifiedText = null;
        SetState(session, ConversationState.Idle);

        if (index < 0)
        {
            RecordModelDecision("none", 0, "mf_moved");
            // Not a tap: the seller moved on. A typed command runs; anything else is a new message.
            if (CommandParser.TryParse(message) is { } command) await ExecuteCommandAsync(seller, session, ctx, command, ct);
            else await HandleFreeformMessageAsync(seller, session, ctx, message, ct);
            return true;
        }

        var profile = Industry(seller);
        var picked = choice.Options[index];
        RecordModelDecision(picked.Action, picked.Score, "mf_picked");
        if (picked.Action == "none")
        {
            // "Kuch aur" is a valid tap, not a misunderstanding: back to idle with a warm line and examples (the quick-action bar follows).
            await ReplyAsync(seller, MessageTemplates.Get("model-first.other", profile.MainLine, profile.OrderExample), ct);
            return true;
        }

        var catalog = await LoadCatalogAsync(seller, ct);
        var context = await BuildTurnContextAsync(seller, ctx, catalog, choice.Message, choice.FromVoice, picked.Action, ct);
        var confirmed = _turnInterpreter is null ? null : await _turnInterpreter.UnderstandAsync(context, choice.Message, null, ct);
        if (confirmed is not null) VerifyOrderReferences(confirmed, choice.Message, context.OrderIds);
        if (confirmed is null || confirmed.Action != picked.Action)
        {
            await ReplyAsync(seller, MessageTemplates.Get("model-first.unclear", profile.MainLine, profile.OrderExample), ct);
            return true;
        }
        await RunOrGuideAsync(seller, session, ctx, Plain(confirmed), catalog, choice.Message, ct, false, guide: true);
        return true;
    }
}

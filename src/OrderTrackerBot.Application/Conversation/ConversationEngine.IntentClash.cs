using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// Clash between unsaved work (an open order draft, a product waiting for Save / price) and a separate global request such as "Naya customer Zia add karo".
// The new request is never read as an item of the draft and never discards it silently: it is held in ClashRequest and the seller picks
// "finish the draft first, then run it" or "drop the draft and run it now". Entity guardrail: text naming a buyer is never looked up as a product.
public partial class ConversationEngine
{
    // Taps of the clash question. The engine matches these labels, so they stay in code (<= 20 chars).
    internal const string ClashFinishTap = "Pehle order save";
    // Same tap while the draft is still missing details (not yet at the Save screen): "save" would be misleading there.
    internal const string ClashCompleteTap = "Order mukammal";
    internal static string ClashFinishLabel(ConversationState state) => state == ConversationState.AwaitingOrderConfirmation ? ClashFinishTap : ClashCompleteTap;
    internal static bool IsClashFinishTap(string text) => text is ClashFinishTap or ClashCompleteTap;
    internal static ChoiceOption[] ClashChoices(ConversationState state) =>
        new[] { new ChoiceOption(ClashFinishLabel(state), ClashFinishLabel(state)), new ChoiceOption(ClashDiscardTap, ClashDiscardTap) };
    internal const string ClashDiscardTap = "Order discard karo";
    // Taps under the "this is still pending" guidance (<= 20 chars: WhatsApp's button limit).
    internal const string RegressYesTap = "Haan, wapas karein";
    internal const string RegressNoTap = "Nahi, rehne dein";
    internal const string LoopExitTap = "🚪 Exit";
    internal const string LoopMenuTap = "📋 Menu";
    internal const string StuckCancelTap = "❌ Cancel Order";
    internal const string StuckSkipTap = "⏭️ Skip / Edit";

    private static readonly RegexOptions ClashOpts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    /// <summary>Words that name a person / buyer (or one of their details): such text is never searched in the product catalog.</summary>
    private static readonly Regex CustomerMarker = new(@"\b(?:customer|client|grahak|gahak|banda|phone|number|address)\b|گاہک|کسٹمر", ClashOpts);

    private static readonly Regex NewCustomerPhrase = new(@"\b(?:naya|nayi|naye|new)\s+(?:customer|client|grahak|gahak|banda)\b", ClashOpts);
    private static readonly Regex CustomerWord = new(@"\b(?:customer|client|grahak|gahak|banda)\b", ClashOpts);
    private static readonly Regex CreateVerb = new(@"\b(?:add|banao|bana|banana|banani|create|jodo|jodna|save|register)\b", ClashOpts);
    // Words left out when the buyer's name is read from the sentence.
    private static readonly HashSet<string> ClashFiller = new(StringComparer.OrdinalIgnoreCase)
    {
        "naya", "nayi", "naye", "new", "customer", "client", "grahak", "gahak", "banda", "add", "karo", "kro", "kar", "karna", "karni", "do", "dein", "den",
        "banao", "bana", "banana", "banani", "create", "jodo", "jodna", "save", "register", "hai", "ka", "ki", "ko", "ye", "yeh", "please", "plz", "phone",
        "number", "address", "no", "ke", "liye", "naam", "name", "se", "aur", "and", "bhi",
        "mat", "nahi", "nahin", "na", "roko", "rok", "rehne", "hain", "ab", "abhi", "wala", "wali",
    };

    private static readonly Regex ActionNegation = new(
        @"\b(?:mat|roko|rok\s+do|rehne\s+do|rehn\s+do)\b|\b(?:add|banao|bana|banani|create|jodo|save)\s+(?:na|nahi|nahin)\b|\b(?:na|nahi|nahin)\s+(?:karo|karna|kare|kijiye|add)\b|مت\s|نہیں\s+کر", ClashOpts);

    /// <summary>"customer Kamran add mat karna": a customer request the seller took back. It runs nothing; it is only acknowledged.</summary>
    internal static bool IsNegatedCustomerRequest(string message, out string name)
    {
        name = "";
        var text = message.Trim();
        if (text.Contains('\n') || !(NewCustomerPhrase.IsMatch(text) || CustomerWord.IsMatch(text) && CreateVerb.IsMatch(text)) || !ActionNegation.IsMatch(text)) return false;
        // The read below stops at the negation words, so the name is the noun before them.
        name = ReadCustomerName(text);
        return true;
    }

    /// <summary>True when the text names a person / buyer or one of their details. The product lookup must not run on it.</summary>
    internal static bool HasCustomerMarker(string message) => CustomerMarker.IsMatch(message);

    /// <summary>Only the proper noun: the first clause, filler skipped, and the name ends at the first verb / negation / remark after it.</summary>
    private static string ReadCustomerName(string text)
    {
        // Only the proper noun: the first clause, filler skipped, and the name ends at the first verb / negation / remark that follows it.
        var clause = text.Split(',', '.', ';', '،', '۔')[0];
        var words = new List<string>();
        foreach (var w in Regex.Split(clause, @"[^\p{L}]+").Where(w => w.Length > 0))
        {
            if (ClashFiller.Contains(w)) { if (words.Count > 0) break; continue; }
            words.Add(w);
            if (words.Count == 2) break;
        }
        return string.Join(' ', words);
    }

    /// <summary>"Naya customer Zia add karo" / "customer Zia 0300... add karo": a request to save a buyer, with the name it carries. False when no name is given.</summary>
    internal static bool TryReadCreateCustomer(string message, out string name, out string? phone)
    {
        name = ""; phone = null;
        var text = message.Trim();
        if (text.Length == 0 || text.Contains('\n')) return false;
        var asksCreate = NewCustomerPhrase.IsMatch(text) || CustomerWord.IsMatch(text) && CreateVerb.IsMatch(text);
        if (!asksCreate || ActionNegation.IsMatch(text)) return false;
        // "Zia ka order" and similar are orders, not a new buyer.
        if (Regex.IsMatch(text, @"\border\b|آرڈر", ClashOpts)) return false;

        var phoneMatch = Regex.Match(JoinSpacedPhones(text), @"\+?\d{10,13}");
        if (phoneMatch.Success && IsPlausiblePhone(phoneMatch.Value)) phone = phoneMatch.Value;
        name = ReadCustomerName(text);
        return name.Length > 0;
    }

    /// <summary>
    /// Runs before the draft's own handlers. True when the message was this clash's question or a tap answering it (the caller persists and returns).
    /// </summary>
    private async Task<bool> TryHandleCustomerClashAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var trimmed = message.Trim();

        // "mark 5 shipped" on a delivered and paid order waits for a Yes / No; any other message drops the question.
        if (ctx.StatusRegression is { } regress)
        {
            ctx.StatusRegression = null;
            var parts = regress.Split(':');
            var yes = trimmed == RegressYesTap || CommandParser.IsAffirmative(trimmed);
            var no = trimmed == RegressNoTap || CommandParser.IsNegative(trimmed) || CancelWords.Contains(trimmed);
            if ((yes || no) && parts.Length == 2 && int.TryParse(parts[0], out var regressId))
            {
                if (no) { await ReplyAsync(seller, MessageTemplates.Get("status.regress.kept", regressId), ct); return true; }
                if (await _db.Orders.Include(o => o.Customer).Include(o => o.Items).FirstOrDefaultAsync(o => o.SellerId == seller.Id && o.Id == regressId, ct) is { } moving)
                {
                    await ApplyStatusChangeAsync(seller, session, ctx, moving, parts[1], ct);
                    return true;
                }
            }
        }

        // The two taps under the "still pending" guidance (SendStuckGuidanceAsync).
        if (session.State == ConversationState.AwaitingOrderMissingFields && ctx.PendingOrder is { } stuck && trimmed is StuckCancelTap or StuckSkipTap)
        {
            var skipped = trimmed == StuckSkipTap ? stuck.Items.Where(i => i.UnitPrice < 0).ToList() : new();
            if (skipped.Count > 0 && skipped.Count < stuck.Items.Count)
            {
                // Skip: the item that is still unresolved leaves the draft; the rest carries on.
                foreach (var item in skipped) stuck.Items.Remove(item);
                ctx.PendingNewProductName = null;
                ctx.PendingMissingField = null;
                await ReplyAsync(seller, MessageTemplates.Get("stuck.skipped", string.Join(", ", skipped.Select(i => i.ProductName))), ct);
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return true;
            }
            await RetractAutoPricesAsync(seller, ctx.PendingOrder, ct);
            ResetFlowContext(ctx);
            SetState(session, ConversationState.Idle);
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.015"), ct);
            return true;
        }

        if (ctx.ClashText is { } heldText)
        {
            if (!HasUnsavedWork(session.State, ctx)) ctx.ClashText = null;
            else if (IsClashFinishTap(trimmed))
            {
                // The draft goes on: its own question is asked again. The held message is not run later, the seller sends it again after saving.
                ctx.ClashText = null;
                await ReplyAsync(seller, MessageTemplates.Get("clash.orderfinish", GuidanceFor(session.State, ctx, seller, _features.Discounts)), ct);
                // A choice question (product / variant / price / delivery) is asked again with its own buttons, so the seller can tap right away.
                if (session.State == ConversationState.AwaitingOrderMissingFields && ctx.PendingOrder is not null
                    && ctx.PendingMissingField is "ProductChoice" or "VariantChoice" or "PriceChoice" or "DeliveryChoice")
                    await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return true;
            }
            else if (trimmed == ClashDiscardTap)
            {
                await RetractAutoPricesAsync(seller, ctx.PendingOrder, ct);
                ctx.ClashText = null;
                ctx.PendingProductJson = null;
                ctx.PendingPriceProducts = null;
                ResetFlowContext(ctx);
                SetState(session, ConversationState.Idle);
                await ReplyAsync(seller, MessageTemplates.Get("clash.orderdiscarded"), ct);
                await HandleFreeformMessageAsync(seller, session, ctx, heldText, ct);
                return true;
            }
            else
            {
                // Still the same question: the draft is untouched. A plain answer to the draft's own step goes on to it; anything else asks again.
                if (IsFieldAnswer(session.State, ctx, trimmed)) { ctx.ClashText = null; return false; }
                await SendChoicesAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("clash.askorder"),
                    ClashChoices(session.State), ct);
                return true;
            }
        }

        if (ctx.ClashRequest is { } held)
        {
            if (!HasUnsavedWork(session.State, ctx)) { ctx.ClashRequest = null; }
            else if (IsClashFinishTap(trimmed))
            {
                // Run it once the draft is saved (or dropped): DrainModelQueueAsync starts it when the session is idle again.
                ctx.ModelQueue.Add(held);
                ctx.ClashRequest = null;
                await ReplyAsync(seller, held.Action.Action == TurnAction.AddCustomer ? MessageTemplates.Get("clash.finish", held.Action.Customer?.Name ?? "") : MessageTemplates.Get("clash.finishrequest"), ct);
                return true;
            }
            else if (trimmed == ClashDiscardTap)
            {
                await RetractAutoPricesAsync(seller, ctx.PendingOrder, ct);
                ctx.ModelQueue.Add(held);
                ctx.ClashRequest = null;
                ctx.PendingProductJson = null;
                ctx.PendingPriceProducts = null;
                ResetFlowContext(ctx);
                SetState(session, ConversationState.Idle);
                await ReplyAsync(seller, MessageTemplates.Get(held.Action.Action == TurnAction.AddCustomer ? "clash.discarded" : "clash.discardedrequest"), ct);
                return true; // the queue runs at the end of this message
            }
            else
            {
                // Anything else leaves the question open: the draft is untouched and the request stays held.
                if (!TryReadCreateCustomer(trimmed, out _, out _) && !CommandParser.IsNegative(trimmed) && !CommandParser.IsAffirmative(trimmed)) return false;
                await AskClashAsync(seller, session, held.Action.Customer?.Name ?? "", ct);
                return true;
            }
        }

        // A whole new order sent where one field of the draft was asked ("Sara, 1 shirt, code FLAT300" when the price is asked): never taken as that field.
        if (session.State == ConversationState.AwaitingOrderMissingFields && ctx.PendingOrder is not null && !IsFieldAnswer(session.State, ctx, trimmed)
            && LooksLikeNewRequest(trimmed))
        {
            ctx.ClashText = message;
            await SendChoicesAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("clash.askorder"),
                ClashChoices(session.State), ct);
            return true;
        }

        // The draft is waiting for a buyer's name / phone: a customer sentence there is the answer, not a clash.
        if (session.State == ConversationState.AwaitingOrderMissingFields && ctx.PendingMissingField is "CustomerName" or "Phone") return false;
        // Taken back ("add mat karna"): nothing is searched or created, and the open draft / question stays as it is.
        if (IsNegatedCustomerRequest(trimmed, out var negated))
        {
            await ReplyAsync(seller, MessageTemplates.Get(negated.Length > 0 ? "clash.negated" : "clash.negated.noname", negated), ct);
            return true;
        }
        if (!HasUnsavedWork(session.State, ctx) || !TryReadCreateCustomer(trimmed, out var name, out var phone)) return false;

        var action = new TurnAction { Action = TurnAction.AddCustomer, Customer = new AiNewCustomer { Name = name, Phone = phone } };
        ctx.ClashRequest = new QueuedModelTurn(action, message);
        await AskClashAsync(seller, session, action.Customer!.Name, ct);
        return true;
    }

    /// <summary>A sentence, not a value: three or more words with letters, and a comma, a line break or a digit (a quantity, a code, a phone) in it.</summary>
    internal static bool LooksLikeNewRequest(string text) =>
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 3 && text.Any(char.IsLetter)
        && (text.Contains(',') || text.Contains('\n') || text.Any(char.IsDigit));

    /// <summary>
    /// True when the text is a valid answer to the field the draft is waiting on (a price, a phone, a 1 / 2 pick, a few plain words for a name),
    /// or when the engine has no rule for that field. Only a text that is no answer, and reads as a sentence, is held as a new request.
    /// </summary>
    internal static bool IsFieldAnswer(ConversationState state, SessionContextData ctx, string text)
    {
        if (state != ConversationState.AwaitingOrderMissingFields) return true;
        var tap = text.Trim();
        // The taps of the bot's own questions are answers, whatever they look like.
        if (tap is CancelDraftTap or KeepDraftTap or SkipDetailTap or ClashFinishTap or ClashCompleteTap or ClashDiscardTap or StuckCancelTap or StuckSkipTap || Array.IndexOf(ConfirmButtonLabels, tap) >= 0) return true;
        if (IsPlainAnswer(ctx, text) || CancelWords.Contains(text.Trim())) return true;
        switch (ctx.PendingMissingField)
        {
            case "NewProductPrice":
                return SpokenNumbers.PriceAmount(text) is not null || decimal.TryParse(text.Replace("Rs.", "", StringComparison.OrdinalIgnoreCase).Replace(",", ""),
                    System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _);
            case "ProductChoice":
                // The suggestion taps ("Silk Suit Rs.8500", "➕ Naya product") answer this question; with a price in them they would otherwise read as a new order.
                if (tap == NewProductButtonTitle || ctx.ProductSuggestions?.Any(s => s.Title == tap) == true) return true;
                return Regex.IsMatch(text, @"^\s*[12](?:\s|$)") || ChoiceAnswer.Parse(text) is not null;
            case "VariantChoice" or "PriceChoice" or "DeliveryChoice":
                return ChoiceAnswer.Parse(text) is not null || SpokenNumbers.PriceAmount(text) is not null;
            case "Phone":
                return IsPlausiblePhone(JoinSpacedPhones(text)) || PhoneLaterWords.IsMatch(text)
                    || new[] { ctx.PendingOrder! }.Concat(ctx.QueuedOrders ?? new List<PendingOrderData>())
                        .Any(o => !string.IsNullOrWhiteSpace(o.CustomerName) && text.Contains(o.CustomerName.Trim(), StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(JoinSpacedPhones(text), @"\d{10}"));
            case "CustomerName":
                return !(text.Any(char.IsDigit) || text.Contains('\n') || text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 5);
            default:
                return true;
        }
    }

    /// <summary>
    /// The answer did not fit the open question: say what is pending, how to finish it and how to leave, with the two taps. Used instead of a bare
    /// "Maaf kijiye" so the seller is never left repeating the same error.
    /// </summary>
    private async Task SendStuckGuidanceAsync(Seller seller, string pending, string howTo, CancellationToken ct)
    {
        _guidedThisTurn = true;
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("stuck.guide", pending, howTo),
            new[] { StuckCancelTap, StuckSkipTap }, ct);
    }

    /// <summary>States that hold a draft or are part of the first setup: they have their own way out (ask first / the setup guidance).</summary>
    private static bool HasOwnEscape(ConversationState state) =>
        state is ConversationState.Idle or ConversationState.AwaitingOrderConfirmation or ConversationState.AwaitingOrderMissingFields
            or ConversationState.AwaitingMultiOrderConfirmation or ConversationState.AwaitingOrderGroupingChoice
        || state.ToString().StartsWith("Onboarding", StringComparison.Ordinal);

    private static readonly Regex ExitWords = new(@"^\s*(?:cancel|stop|exit|back)\s*[.!]?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// "cancel" / "band karo" / "rok do" / "mat karo" leave any open question that holds no draft (a date range, a payment method, a receipt pick, a
    /// discount form, ...): nobody is stuck repeating an answer the step cannot accept. A question that holds an unsaved draft asks first instead.
    /// </summary>
    /// <summary>
    /// After the open question refused an answer and nothing changed, a second refusal in a row gets the same three things every time: what is open,
    /// what to type, and the way out (two buttons). The first refusal keeps the step's own message.
    /// </summary>
    private async Task NoteQuestionProgressAsync(Seller seller, ConversationSession session, SessionContextData ctx, ConversationState before, string contextBefore, CancellationToken ct)
    {
        if (before == ConversationState.Idle || HasOwnEscape(before) || session.State != before || VerbatimStates.Contains(before) || _guidedThisTurn) return;
        var unchanged = ctx.ToJson() == contextBefore;
        if (!unchanged) { ctx.NoProgressCount = 0; return; }
        ctx.NoProgressCount++;
        if (ctx.NoProgressCount < 2) return;
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("loop.guide", GuidanceFor(before, ctx, seller), ExampleFor(before, seller)),
            new[] { LoopExitTap, LoopMenuTap }, ct);
    }

    /// <summary>One concrete line to type for the open question: a yes / no for a confirmation, a number for a pick, otherwise the shop's own example order.</summary>
    private static string ExampleFor(ConversationState state, Seller seller) => state switch
    {
        ConversationState.AwaitingCancelConfirmation or ConversationState.AwaitingBulkStatusConfirmation or ConversationState.AwaitingCodCollectedConfirmation
            or ConversationState.AwaitingResetConfirmation or ConversationState.AwaitingDeleteCustomerConfirmation or ConversationState.AwaitingLoyaltyDiscountConfirmation
            or ConversationState.AwaitingSupportReplyConfirmation or ConversationState.AwaitingImportConfirmation or ConversationState.AwaitingVoiceConfirmation
            or ConversationState.AwaitingDuplicateOrderConfirmation or ConversationState.AwaitingModelStatusConfirmation => "\"Haan\" / \"Nahi\"",
        ConversationState.AwaitingClarificationChoice or ConversationState.AwaitingRuntimeFilterChoice or ConversationState.AwaitingBroadcastAudienceChoice
            or ConversationState.AwaitingBroadcastChannelChoice or ConversationState.AwaitingReceiptOrderChoice or ConversationState.AwaitingSupportQueryPick => "\"1\"",
        ConversationState.AwaitingLanguageChoice => "\"English\"",
        _ => Industry(seller).OrderExample,
    };

    private bool _guidedThisTurn;

    private async Task<bool> TryEscapeQuestionAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var guided = GuidedStates.Contains(session.State);
        // A parked photo kind (chosen from "photo import", waiting for its photo) is dropped by a plain cancel while idle.
        if (session.State == ConversationState.Idle && ctx.PendingPhotoKind is not null && ExitWords.IsMatch(message.Trim()))
        {
            ClearPendingPhoto(ctx);
            await ReplyAsync(seller, MessageTemplates.Get("escape.left"), ct);
            return true;
        }
        if (HasOwnEscape(session.State) || (!guided && HasUnsavedWork(session.State, ctx))) return false;
        var text = message.Trim();
        if (text == LoopMenuTap)
        {
            ResetFlowContext(ctx);
            SetState(session, ConversationState.Idle);
            await ExecuteCommandAsync(seller, session, ctx, new ParsedCommand { Kind = CommandKind.Menu }, ct);
            return true;
        }
        if (text == LoopExitTap || text == GuidedCancelTap) text = "cancel";
        // Every guided question is left by "cancel" / "band karo" / "rok do" / "nahi" (the date question too); "band karo" / "rok do" / "mat karo" leave any open question.
        // "nahi" is the keep / discard answer while editing an order (its own tested question), so only the other cancel words leave edit mode.
        var leave = ExitWords.IsMatch(text) || StopPhrase.IsMatch(text) || guided && session.State != ConversationState.AwaitingOrderEdit && CancelWords.Contains(text);
        var openCommand = guided && GuidedCommandWords.Contains(text);
        if (!leave && !openCommand) return false;
        // A draft that holds unsaved work is never dropped on a word: the seller taps first (same as the other open questions).
        if (guided && HasUnsavedWork(session.State, ctx))
        {
            await AskBeforeDiscardAsync(seller, session.State, ctx, ct);
            return true;
        }
        var leftState = session.State;
        ResetFlowContext(ctx);
        ctx.PendingEditField = null;
        SetState(session, ConversationState.Idle);
        if (openCommand)
        {
            await ExecuteCommandAsync(seller, session, ctx, CommandParser.TryParse(text) ?? new ParsedCommand { Kind = CommandKind.Menu }, ct);
            return true;
        }
        // The date question keeps its own "band kar diya" reply, as before.
        await ReplyAsync(seller, MessageTemplates.Get(leftState == ConversationState.AwaitingCustomDateRange ? "flows.003" : "escape.left"), ct);
        return true;
    }

    private async Task AskClashAsync(Seller seller, ConversationSession session, string name, CancellationToken ct) =>
        await SendChoicesAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("clash.ask", name),
            ClashChoices(session.State), ct);
}

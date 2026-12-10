using System.Text.RegularExpressions;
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
    internal const string ClashDiscardTap = "Order discard karo";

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
    };

    /// <summary>True when the text names a person / buyer or one of their details. The product lookup must not run on it.</summary>
    internal static bool HasCustomerMarker(string message) => CustomerMarker.IsMatch(message);

    /// <summary>"Naya customer Zia add karo" / "customer Zia 0300... add karo": a request to save a buyer, with the name it carries. False when no name is given.</summary>
    internal static bool TryReadCreateCustomer(string message, out string name, out string? phone)
    {
        name = ""; phone = null;
        var text = message.Trim();
        if (text.Length == 0 || text.Contains('\n')) return false;
        var asksCreate = NewCustomerPhrase.IsMatch(text) || CustomerWord.IsMatch(text) && CreateVerb.IsMatch(text);
        if (!asksCreate) return false;
        // "Zia ka order" and similar are orders, not a new buyer.
        if (Regex.IsMatch(text, @"\border\b|آرڈر", ClashOpts)) return false;

        var phoneMatch = Regex.Match(JoinSpacedPhones(text), @"\+?\d{10,13}");
        if (phoneMatch.Success && IsPlausiblePhone(phoneMatch.Value)) phone = phoneMatch.Value;
        var words = Regex.Split(text, @"[^\p{L}]+").Where(w => w.Length > 0 && !ClashFiller.Contains(w)).Take(3).ToList();
        name = string.Join(' ', words);
        return name.Length > 0;
    }

    /// <summary>
    /// Runs before the draft's own handlers. True when the message was this clash's question or a tap answering it (the caller persists and returns).
    /// </summary>
    private async Task<bool> TryHandleCustomerClashAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var trimmed = message.Trim();

        if (ctx.ClashRequest is { } held)
        {
            if (!HasUnsavedWork(session.State, ctx)) { ctx.ClashRequest = null; }
            else if (trimmed == ClashFinishTap)
            {
                // Run it once the draft is saved (or dropped): DrainModelQueueAsync starts it when the session is idle again.
                ctx.ModelQueue.Add(held);
                ctx.ClashRequest = null;
                await ReplyAsync(seller, MessageTemplates.Get("clash.finish", held.Action.Customer?.Name ?? ""), ct);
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
                await ReplyAsync(seller, MessageTemplates.Get("clash.discarded"), ct);
                return true; // the queue runs at the end of this message
            }
            else
            {
                // Anything else leaves the question open: the draft is untouched and the request stays held.
                if (!TryReadCreateCustomer(trimmed, out _, out _) && !CommandParser.IsNegative(trimmed) && !CommandParser.IsAffirmative(trimmed)) return false;
                await AskClashAsync(seller, held.Action.Customer?.Name ?? "", ct);
                return true;
            }
        }

        // The draft is waiting for a buyer's name / phone: a customer sentence there is the answer, not a clash.
        if (session.State == ConversationState.AwaitingOrderMissingFields && ctx.PendingMissingField is "CustomerName" or "Phone") return false;
        if (!HasUnsavedWork(session.State, ctx) || !TryReadCreateCustomer(trimmed, out var name, out var phone)) return false;

        var action = new TurnAction { Action = TurnAction.AddCustomer, Customer = new AiNewCustomer { Name = name, Phone = phone } };
        ctx.ClashRequest = new QueuedModelTurn(action, message);
        await AskClashAsync(seller, action.Customer!.Name, ct);
        return true;
    }

    private async Task AskClashAsync(Seller seller, string name, CancellationToken ct) =>
        await SendChoicesAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("clash.ask", name),
            new[] { new ChoiceOption(ClashFinishTap, ClashFinishTap), new ChoiceOption(ClashDiscardTap, ClashDiscardTap) }, ct);
}

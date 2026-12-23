using System.Globalization;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Application.Time;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// What the understanding call is told about this seller's moment (orders with their money and day, the open draft, what was last talked about),
// and the readings that need more than a command: a change to the open draft, "I am lost", undo, a receipt.
public partial class ConversationEngine
{
    /// <summary>What the understanding call is told besides the message: the shop, the likely products, customers, latest orders, the draft and recent chat.</summary>
    private async Task<TurnContext> BuildTurnContextAsync(Seller seller, SessionContextData ctx, List<CatalogEntry> catalog, string message, bool fromVoice,
        string? confirmedAction, CancellationToken ct)
    {
        // A catalog this small is sent whole, so a product can be matched by meaning ("mardana jora") and not only by a shared word.
        var shortlist = catalog.Count <= ModelFirstCatalogShortlist ? catalog : SoundMatch.Shortlist(message, catalog, c => c.Label, ModelFirstCatalogShortlist);
        // The same context the voice rewrite already reads: latest orders, saved customers with their history, and the last chat lines.
        // Chat older than a YES / NO can live is left out: the model took a dead question's product for the new message and asked about it again.
        var voice = await LoadVoiceContextAsync(seller, catalog, ct, chatSince: _clock.GetUtcNow().UtcDateTime - Safety.SafetyGateway.ConfirmationTtl);
        var industry = Industry(seller);
        var (lastDiscussed, lastOrderId) = await DescribeLastDiscussedAsync(seller, ctx, ct);
        var orderIds = voice.Recent.Select(o => o.Id).ToList();
        if (lastOrderId is { } last && !orderIds.Contains(last)) orderIds.Add(last);
        return new TurnContext
        {
            BusinessName = seller.BusinessName ?? "",
            ShopType = industry.DeliveryHeavy ? $"{industry.Title} (most orders are delivered)" : industry.Title,
            Catalog = shortlist.Select(c => new AiCatalogItem { Name = c.Label, Price = c.Product.Price }).ToList(),
            CatalogSize = catalog.Count,
            RecentOrders = voice.Recent.Select(DescribeOrderForTurn).ToList(),
            OrderIds = orderIds,
            KnownCustomers = voice.KnownCustomers,
            RecentExchanges = voice.Exchanges.Skip(Math.Max(0, voice.Exchanges.Count - TurnHistoryLines)).ToList(),
            FromVoice = fromVoice,
            Situation = TurnSituation(seller),
            HasUnsavedWork = seller.Session is { } open && HasUnsavedWork(open.State, ctx),
            ActiveDraft = DescribeDraft(ctx.PendingOrder),
            LastDiscussed = lastDiscussed,
            ConfirmedAction = confirmedAction,
        };
    }

    private static string Amount(decimal value) => "Rs." + value.ToString("0.##", CultureInfo.InvariantCulture);

    private string DescribeOrderForTurn(Order o)
    {
        var day = SellerClock.ToLocal(null, o.CreatedAt).Date;
        var ago = (SellerClock.ToLocal(null, _clock.GetUtcNow().UtcDateTime).Date - day).Days;
        var when = ago switch { <= 0 => "today (aaj)", 1 => "yesterday (kal)", _ => $"{ago} days ago" };
        var items = string.Join(", ", o.Items.Select(i => $"{i.Quantity}x {i.ProductNameSnapshot}"));
        return $"#{o.Id} {o.Customer?.Name} {o.Status}, {when} {day:dd MMM}: {items}; total {Amount(o.Total)}, paid {Amount(o.AmountPaid)}, baqi {Amount(OrderMoney.Balance(o))}";
    }

    private static string? DescribeDraft(PendingOrderData? draft)
    {
        if (draft is null) return null;
        var items = string.Join(", ", draft.Items.Select((i, n) => $"{n + 1}) {i.Quantity}x {i.ProductName}{(i.UnitPrice >= 0 ? " @ " + Amount(i.UnitPrice) : " (no price yet)")}"));
        return $"customer {draft.CustomerName ?? "not given"}, phone {draft.Phone ?? "not given"}, address {draft.Address ?? "not given"}; items: {(items.Length == 0 ? "none" : items)}; " +
               $"delivery {(draft.DeliveryCharge is { } d ? Amount(d) : "usual")}, advance {Amount(draft.AdvancePaid ?? 0)}, total {Amount(draft.Total)}";
    }

    private async Task<(string? Text, int? OrderId)> DescribeLastDiscussedAsync(Seller seller, SessionContextData ctx, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var orderId = ctx.LastOrderAt is { } orderAt && now - orderAt <= RecentCustomerWindow ? ctx.LastOrderId : null;
        var customerId = ctx.LastCustomerAt is { } customerAt && now - customerAt <= RecentCustomerWindow ? ctx.LastCustomerId : null;
        var parts = new List<string>();
        if (orderId is { } id)
        {
            var order = await _db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id && o.SellerId == seller.Id, ct);
            if (order is null) orderId = null;
            else { parts.Add($"order #{order.Id}"); customerId ??= order.CustomerId; }
        }
        if (customerId is { } cid && await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cid && c.SellerId == seller.Id && c.DeletedAt == null, ct) is { } customer)
            parts.Add($"customer {customer.Name}{(customer.Phone is null ? "" : ", " + customer.Phone)}");
        return (parts.Count == 0 ? null : string.Join("; ", parts), orderId);
    }

    /// <summary>
    /// An order id the model took from the context ("kal wala order") counts only when that order really was in the context, and the seller did not
    /// say a different number next to "order". Every write on it still asks YES first.
    /// </summary>
    private static void VerifyOrderReferences(TurnAction action, string message, IReadOnlyList<int> shown)
    {
        foreach (var a in new[] { action }.Concat(action.Also))
        {
            a.OrderRefVerified = false;
            if (!a.OrderByReference || a.OrderId is not { } id || !shown.Contains(id)) continue;
            var said = SaidNumbers(message);
            if (HasExplicitOrderReference(message) && said.Count > 0 && !said.Contains(id)) continue;
            a.OrderRefVerified = true;
        }
    }

    // ---- lost or upset ----

    private async Task SendConfusedHelpAsync(Seller seller, ConversationSession session, SessionContextData ctx, CancellationToken ct)
    {
        var open = session.State != ConversationState.Idle || HasUnsavedWork(session.State, ctx);
        var titles = open ? new[] { "Undo", "Cancel", "Menu" } : new[] { "Undo", "Menu" };
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get("model-first.confused", GuidanceFor(session.State, ctx, seller, _features.Discounts)), titles, ct);
    }

    // ---- undo and receipt ----

    private async Task AskModelUndoAsync(Seller seller, ConversationSession session, SessionContextData ctx, CancellationToken ct)
    {
        // An open draft is not the "last thing done": nothing is reversed behind it.
        if (HasUnsavedWork(session.State, ctx))
        {
            await SendConfusedHelpAsync(seller, session, ctx, ct);
            return;
        }
        var last = await _db.ActionLogs.Where(a => a.SellerId == seller.Id && !a.Undone).OrderByDescending(a => a.Id).FirstOrDefaultAsync(ct);
        if (last is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.007"), ct);
            return;
        }
        ctx.ModelEdit = new ModelEditData { Kind = TurnAction.Undo, LogId = last.Id };
        SetState(session, ConversationState.AwaitingModelStatusConfirmation);
        await AskYesNoAsync(seller, last.OrderId is { } orderId
            ? MessageTemplates.Get("model-first.undo.order", orderId)
            : MessageTemplates.Get("model-first.undo.last"), ct);
    }

    private async Task RunModelUndoAsync(Seller seller, ModelEditData edit, CancellationToken ct)
    {
        var log = await _db.ActionLogs.FirstOrDefaultAsync(a => a.Id == edit.LogId && a.SellerId == seller.Id && !a.Undone, ct);
        if (log is null) await ReplyAsync(seller, MessageTemplates.Get("commands2.007"), ct);
        else await HandleUndoAsync(seller, ct, log);
    }

    /// <summary>The receipt of the order said or pointed at; else the named customer's latest; else the last one talked about; else the newest.</summary>
    private async Task SendModelReceiptAsync(Seller seller, SessionContextData ctx, TurnAction action, int? orderId, CancellationToken ct)
    {
        if (orderId is null && await ModelCustomerAsync(seller, action.CustomerName, ct) is { } customer)
            orderId = (await FindLatestOrderByCustomerNameAsync(seller, customer.Name, ct))?.Id;
        orderId ??= ctx.LastOrderId;
        orderId ??= await _db.Orders.Where(o => o.SellerId == seller.Id && o.Status != OrderStatus.Cancelled)
            .OrderByDescending(o => o.Id).Select(o => (int?)o.Id).FirstOrDefaultAsync(ct);
        // A real order id, never a position in the last list shown.
        ctx.LastListOrderIds = null;
        await HandleReceiptAsync(seller, ctx, new ParsedCommand { Kind = CommandKind.Receipt, Number = orderId }, ct);
    }

    // ---- changes to the open draft, in the seller's own words ----

    /// <summary>The fixed draft syntax ("item 1 qty 3", "name Ali", "discount 300"): the draft step reads it itself.</summary>
    private static bool IsDraftSyntax(string text) =>
        DraftItemEdit.IsMatch(text) || DraftFieldEdit.IsMatch(text) || ManualDiscount.IsMatch(text);

    private static bool IsDraftChange(TurnAction action, PendingOrderData draft, string message)
    {
        if (SaidOrderId(action, message) is not null) return false;
        // Another buyer named is a request about that buyer, not this draft.
        var sameBuyer = string.IsNullOrWhiteSpace(action.CustomerName) || SaidName(action.CustomerName, draft.CustomerName ?? "");
        return action.Action switch
        {
            TurnAction.EditOrder => sameBuyer && action.OrderEdits.Count > 0,
            TurnAction.EditCustomer => sameBuyer && action.Field is "name" or "phone" or "address" && !string.IsNullOrWhiteSpace(action.Value),
            TurnAction.SetDelivery => sameBuyer && action.Amount is not null,
            TurnAction.RecordPayment => sameBuyer && (action.Amount is > 0 || action.PaidHalf),
            _ => false,
        };
    }

    /// <summary>
    /// Applies the model's reading to the unsaved draft and shows it again; nothing is saved before YES. A price, charge, phone or name the seller
    /// did not say is not applied. False = the message is not a change to the draft.
    /// </summary>
    private async Task<bool> TryEditOpenDraftAsync(Seller seller, ConversationSession session, SessionContextData ctx, TurnAction action,
        List<CatalogEntry> catalog, string message, Func<Task>? beforeRun, CancellationToken ct)
    {
        if (ctx.PendingOrder is not { } draft
            || session.State is not (ConversationState.AwaitingOrderConfirmation or ConversationState.AwaitingOrderMissingFields)) return false;
        var requests = new[] { action }.Concat(action.Also).ToList();
        // "1000 advance mil gaya, aur 300 petrol ka kharcha": the draft is changed first, the other request waits in the queue until the draft is answered.
        var changes = requests.Where(a => IsDraftChange(a, draft, message)).ToList();
        var later = requests.Except(changes).ToList();
        if (changes.Count == 0 || changes[0] != action || later.Any(a => !RequestActions.Contains(a.Action))) return false;

        if (beforeRun is not null) await beforeRun();
        RepairDictatedPhones(action, message);
        var said = SaidNumbers(message);
        bool Said(decimal figure) => said.Contains((long)Math.Round(figure, MidpointRounding.AwayFromZero));
        var manualDiscount = false;
        foreach (var change in changes)
        {
            string? problem = null;
            switch (change.Action)
            {
                case TurnAction.EditCustomer:
                    var value = change.Value!.Trim();
                    if (change.Field == "address") draft.Address = value;
                    else if (change.Field == "name" && SaidName(value, message)) draft.CustomerName = value;
                    else if (change.Field == "phone" && IsPlausiblePhone(value)
                             && SpokenNumbers.SpokenDigits(message).Contains(new string(value.Where(char.IsDigit).ToArray())[^10..], StringComparison.Ordinal))
                        draft.Phone = value;
                    else problem = MessageTemplates.Get("model-amount.001", value);
                    break;
                case TurnAction.SetDelivery:
                    if (SaidDelivery(change, message)) draft.DeliveryCharge = change.Amount;
                    else problem = MessageTemplates.Get("model-amount.001", change.Amount!.Value.ToString("0.##", CultureInfo.InvariantCulture));
                    break;
                case TurnAction.RecordPayment:
                    if (change.Amount is > 0 && Said(change.Amount.Value)) draft.AdvancePaid = change.Amount;
                    else if (change.PaidHalf && change.Amount is null) draft.AdvancePaid = Math.Round(draft.Total / 2, 0, MidpointRounding.AwayFromZero);
                    else problem = MessageTemplates.Get("model-amount.001", change.Amount?.ToString("0.##", CultureInfo.InvariantCulture) ?? "advance");
                    break;
                default:
                    if (change.OrderEdits.Count == 2 && change.OrderEdits.FirstOrDefault(e => e.Op == "remove") is { } gone && change.OrderEdits.FirstOrDefault(e => e.Op == "add") is { } instead)
                    {
                        problem = SwapDraftLine(draft, gone, instead, catalog, Said);
                        break;
                    }
                    foreach (var edit in change.OrderEdits)
                    {
                        problem = edit.Op == "discount" && !_features.Discounts ? MessageTemplates.Get("feature.inactive") : ApplyDraftLineEdit(draft, edit, catalog, Said);
                        if (edit.Op == "discount" && problem is null) manualDiscount = true;
                        if (problem is not null) break;
                    }
                    break;
            }
            if (problem is not null)
            {
                await SendDraftConfirmationAsync(seller, problem + "\n\n" + BuildConfirmationText(seller.PreferredLanguage, draft), ct);
                return true;
            }
        }

        if (!manualDiscount && draft.DiscountCode != ManualDiscountCode) await ApplyDiscountAsync(seller, draft, ct);
        ctx.PendingMissingField = null;
        ctx.PendingNewProductName = null;
        ctx.ProductSuggestions = null;
        ctx.ModelQueue.AddRange(later.Select(a => new QueuedModelTurn(Plain(a), message)));
        await ContinueResolvingDraftAsync(seller, session, ctx, ct);
        if (later.Count > 0) await SendParkedNoticeAsync(seller, session, ctx, ct);
        return true;
    }

    /// <summary>
    /// "red nahi blue": one line replaced by another, also when it is the order's only line. The new line keeps the old quantity unless the seller said one.
    /// Null when applied; otherwise what to tell the seller, with the draft unchanged.
    /// </summary>
    private static string? SwapDraftLine(PendingOrderData draft, AiOrderEdit gone, AiOrderEdit instead, List<CatalogEntry> catalog, Func<decimal, bool> said)
    {
        if (DraftLine(draft, gone.Item) is not { } old) return MessageTemplates.Get("model-draft.noline", gone.Item ?? "?");
        if (string.IsNullOrWhiteSpace(instead.Item)) return MessageTemplates.Get("model-draft.noline", "?");
        var entry = FindCatalogEntry(catalog, instead.Item);
        var sameProduct = entry is not null && old.ProductName.StartsWith(entry.Product.Name, StringComparison.OrdinalIgnoreCase);
        var quantity = instead.Quantity ?? (sameProduct ? old.Quantity : 1);
        if (quantity is < 1 or > MaxEditQuantity || quantity > 1 && quantity != old.Quantity && !said(quantity)) return MessageTemplates.Get("order-flow.edit.006", MaxEditQuantity);
        var line = new PendingOrderItemData { ProductName = instead.Item.Trim(), Quantity = quantity, UnitPrice = -1m };
        if (entry is not null) ApplyCatalogEntry(line, entry);
        if (entry is not null && draft.Items.FirstOrDefault(i => i != old && i.ProductId == entry.Product.Id) is { } already)
        {
            already.Quantity += quantity;
            already.PackCount = null;
            draft.Items.Remove(old);
        }
        else draft.Items[draft.Items.IndexOf(old)] = line;
        return null;
    }

    /// <summary>One change to the draft's lines. Null when applied; otherwise what to tell the seller.</summary>
    private static string? ApplyDraftLineEdit(PendingOrderData draft, AiOrderEdit edit, List<CatalogEntry> catalog, Func<decimal, bool> said)
    {
        var line = DraftLine(draft, edit.Item);
        if (edit.Op == "discount")
        {
            var figure = edit.Price ?? edit.Quantity;
            if (figure is not > 0 || !said(figure.Value)) return MessageTemplates.Get("model-amount.001", figure?.ToString() ?? "discount");
            var subtotal = draft.Items.Where(i => i.UnitPrice >= 0).Sum(i => i.UnitPrice * i.Quantity);
            draft.DiscountAmount = Math.Min(subtotal, edit.Price is { } rupees ? rupees : Math.Round(subtotal * Math.Min(edit.Quantity!.Value, 100) / 100m, 2));
            draft.DiscountCode = ManualDiscountCode;
            return null;
        }
        if (edit.Op == "add")
        {
            var add = edit.Quantity ?? 1;
            if (add is < 1 or > MaxEditQuantity || add > 1 && !said(add)) return MessageTemplates.Get("order-flow.edit.006", MaxEditQuantity);
            // "1 blue bhi" next to a red one is another listing, not one more red.
            var listed = string.IsNullOrWhiteSpace(edit.Item) ? null : FindCatalogEntry(catalog, edit.Item);
            if (listed is not null) line = draft.Items.FirstOrDefault(i => i.ProductId == listed.Product.Id);
            if (line is not null)
            {
                line.Quantity += add;
                line.PackCount = null;
                return null;
            }
            if (string.IsNullOrWhiteSpace(edit.Item)) return MessageTemplates.Get("model-draft.noline", "?");
            var added = new PendingOrderItemData { ProductName = edit.Item.Trim(), Quantity = add, UnitPrice = -1m };
            if (listed is not null) ApplyCatalogEntry(added, listed);
            draft.Items.Add(added);
            return null;
        }
        if (line is null) return MessageTemplates.Get("model-draft.noline", edit.Item ?? "?");
        switch (edit.Op)
        {
            case "remove":
                if (draft.Items.Count == 1) return MessageTemplates.Get("order-flow.edit.005");
                draft.Items.Remove(line);
                return null;
            case "set_price":
                if (edit.Price is not { } price || price > MaxProductPrice || !said(price))
                    return MessageTemplates.Get("model-amount.001", edit.Price?.ToString("0.##", CultureInfo.InvariantCulture) ?? "rate");
                // This order's price for the line only: the catalog is not touched.
                line.UnitPrice = price;
                line.StatedPrice = null;
                line.PriceDecided = true;
                line.AutoPriceArm = null;
                return null;
            case "set_quantity":
                if (edit.Quantity is not { } quantity || quantity < 1 || quantity > MaxEditQuantity || !said(quantity))
                    return MessageTemplates.Get("order-flow.edit.006", MaxEditQuantity);
                line.Quantity = quantity;
                line.PackCount = null;
                return null;
            default:
                return MessageTemplates.Get("model-draft.noline", edit.Item ?? "?");
        }
    }

    /// <summary>The draft line an edit means: the only line when no item is named, else the one line whose name shares the words or sound.</summary>
    private static PendingOrderItemData? DraftLine(PendingOrderData draft, string? item)
    {
        if (string.IsNullOrWhiteSpace(item)) return draft.Items.Count == 1 ? draft.Items[0] : null;
        var exact = draft.Items.Where(i => SameProductName(i.ProductName, item)).ToList();
        if (exact.Count == 1) return exact[0];
        var sounds = draft.Items.Where(i => SoundMatch.Score(item, i.ProductName) >= 0.5).ToList();
        return sounds.Count == 1 ? sounds[0] : null;
    }
}

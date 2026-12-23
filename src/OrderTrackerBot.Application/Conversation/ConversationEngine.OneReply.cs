using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// Work on several items (variants, orders, edits) answers with one message, not one per item.
public partial class ConversationEngine
{
    /// <summary>One saved product line. <paramref name="Row"/> is its line in a list; <paramref name="Existing"/> is set when the product was already in the catalog.</summary>
    private sealed record SavedListing(Product Product, string Row, string? Existing, List<Product> Siblings);

    /// <summary>Runs the work with its text replies held back, and returns them. Questions with buttons are still sent at once.</summary>
    private async Task<List<string>> HoldRepliesAsync(Func<Task> work)
    {
        var outer = _batchReplies;
        var held = _batchReplies = new List<string>();
        try { await work(); }
        finally { _batchReplies = outer; }
        return held;
    }

    /// <summary>The replies as one text; a paragraph they share (the "status update" heading) is written once.</summary>
    private static string JoinReplies(IEnumerable<string> replies) =>
        string.Join("\n\n", replies.SelectMany(r => r.Split("\n\n")).Select(p => p.Trim('\n')).Where(p => p.Length > 0).Distinct());

    private async Task SendAsOneReplyAsync(Seller seller, Func<Task> work, CancellationToken ct)
    {
        var text = JoinReplies(await HoldRepliesAsync(work));
        if (text.Length > 0) await ReplyAsync(seller, text, ct);
    }

    // COD orders delivered inside a status batch: the cash question is asked once, after the whole batch.
    private List<Order>? _batchCodDelivered;

    /// <summary>
    /// Several status changes, one reply. One COD order left unpaid gets the usual cash question, naming the order. For several, one YES cannot say
    /// which were paid, so the line to type is shown instead.
    /// </summary>
    private async Task RunStatusBatchAsync(Seller seller, ConversationSession session, SessionContextData ctx, Func<Task> work, CancellationToken ct)
    {
        var delivered = _batchCodDelivered = new List<Order>();
        List<string> replies;
        try { replies = await HoldRepliesAsync(work); }
        finally { _batchCodDelivered = null; }

        var unpaid = delivered.Where(o => o.Status == OrderStatus.Delivered && o.PaymentStatus == PaymentStatus.Unpaid).DistinctBy(o => o.Id).ToList();
        if (unpaid.Count == 1)
        {
            ctx.CodCollectedOrderId = unpaid[0].Id;
            SetState(session, ConversationState.AwaitingCodCollectedConfirmation);
            replies.Add(MessageTemplates.Get("commands.status.cod.one", unpaid[0].Id));
            await AskYesNoAsync(seller, JoinReplies(replies), ct);
            return;
        }
        if (unpaid.Count > 1)
            replies.Add(MessageTemplates.Get("commands.status.cod.many", string.Join(", ", unpaid.Select(o => $"#{o.Id}")), unpaid[0].Id));
        if (JoinReplies(replies) is { Length: > 0 } text) await ReplyAsync(seller, text, ct);
    }

    /// <summary>One message for everything a save did: the new products (variants grouped), the ones already in the catalog, then the notes.</summary>
    private async Task SendSavedListingsAsync(Seller seller, IReadOnlyList<SavedListing> batch, CancellationToken ct,
        IEnumerable<string>? before = null, IEnumerable<string>? after = null)
    {
        var parts = new List<string>(before ?? Array.Empty<string>());
        var added = batch.Where(b => b.Existing is null).Select(b => b.Product).ToList();
        parts.AddRange(added.GroupBy(ListingGroup).Select(g => NewProductText(g.ToList())));
        parts.AddRange(batch.Where(b => b.Existing is not null).Select(b => b.Existing!));

        // Variants the catalog had before this save, so the seller sees the listings were kept apart.
        var savedIds = batch.Select(b => b.Product.Id).ToHashSet();
        var siblings = batch.Where(b => b.Existing is null).SelectMany(b => b.Siblings).Where(p => !savedIds.Contains(p.Id)).DistinctBy(p => p.Id).ToList();
        if (siblings.Count > 0) parts.Add(MessageTemplates.Get("variants.004", string.Join(", ", siblings.Select(Formatters.ProductMatchLabel))));
        if (CounterTip(seller, batch) is { } tip) parts.Add(tip);
        if (after is not null) parts.AddRange(after);
        if (parts.Count == 0) return;

        var text = string.Join("\n\n", parts);
        if (added.Count > 0 && SavedProductButtonBody(seller, text) is { } body)
        {
            // One message: what was saved, what to do next, and the taps. Being interactive, it also keeps the shortcut bar away.
            _productSavedWithButtons = true;
            _lastReply = body;
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, body, new[] { "🛍️ Add product", "📋 Catalog", MenuLabel(seller.PreferredLanguage) }, ct);
        }
        else await ReplyAsync(seller, text, ct);
    }

    // Variants of one product: same name, pack, price and details; only the colour / size differ.
    private static (string, string, decimal, string) ListingGroup(Product p) => (p.Name.ToLowerInvariant(), p.UnitType, p.UnitQty, SavedProductRows(p));

    /// <summary>The saved text of one new product; its variants (same price and details) are listed by colour.</summary>
    private static string NewProductText(IReadOnlyList<Product> variants)
    {
        var first = variants[0];
        if (variants.Count == 1) return MessageTemplates.Get("product.saved", Formatters.ProductLabel(first), SavedProductRows(first));
        var name = Formatters.ProductLabel(new Product { Name = first.Name, UnitType = first.UnitType, UnitQty = first.UnitQty });
        var price = Formatters.Money(first.Price) + ProductDetailsText(first, withStock: false);
        var rows = VariantRows(variants);
        return first.StockQty is { } each
            ? MessageTemplates.Get("product.saved.variants.stock", name, price, ProductPack.Of(first)?.StockText(each) ?? each.ToString(), variants.Count, rows)
            : MessageTemplates.Get("product.saved.variants", name, price, variants.Count, rows);
    }

    /// <summary>"- Pink: XS, S, M" per colour; one line of sizes or of colours when the product has only those.</summary>
    internal static string VariantRows(IReadOnlyList<Product> variants)
    {
        if (variants.All(p => string.IsNullOrWhiteSpace(p.Size))) return "  - " + string.Join(", ", variants.Select(p => p.Color));
        return string.Join("\n", variants.GroupBy(p => p.Color?.Trim() ?? "", StringComparer.OrdinalIgnoreCase).Select(g =>
        {
            var sizes = string.Join(", ", g.Select(p => p.Size).Where(s => !string.IsNullOrWhiteSpace(s)));
            return "  - " + (g.Key.Length == 0 ? sizes : sizes.Length == 0 ? g.Key : $"{g.Key}: {sizes}");
        }));
    }

    // A shop that sells only at the counter: a new product is saved to the catalog, and a sale is written with "walkin" (no product question on the way).
    // Once per save, and not for another colour / size of a product the catalog already had.
    private string? CounterTip(Seller seller, IReadOnlyList<SavedListing> batch) =>
        seller.SalesMode == "counter" && !IsOutOfMvp(CommandKind.WalkInSale) && batch.FirstOrDefault(b => b.Existing is null && b.Siblings.Count == 0) is { } first
            ? MessageTemplates.Get("counter-tip.001", first.Product.Name) : null;
}

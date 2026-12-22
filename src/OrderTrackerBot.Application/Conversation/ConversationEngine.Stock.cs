using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

// Stock: products with a StockQty are tracked; untracked (null) ones are never touched. Every active order "holds" its items'
// quantities and a cancelled/returned one holds nothing, so each change (save, cancel, return, edit, undo) only applies the
// difference between the order's footprint before and after — stock can't be counted twice.
public partial class ConversationEngine
{
    private const int LowStockThreshold = 3;
    /// <summary>An order that leaves a product with this many or fewer pieces adds a warning to the order reply.</summary>
    private const int OrderStockWarningLevel = 2;
    private readonly List<string> _stockWarnings = new();

    private static Dictionary<int, int> StockFootprint(Order order) =>
        order.Status is OrderStatus.Cancelled or OrderStatus.Returned
            ? new Dictionary<int, int>()
            : order.Items.Where(i => i.ProductId is not null).GroupBy(i => i.ProductId!.Value).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));

    private async Task ApplyStockChangeAsync(Seller seller, Dictionary<int, int> before, Dictionary<int, int> after, CancellationToken ct)
    {
        foreach (var productId in before.Keys.Union(after.Keys))
        {
            var delta = after.GetValueOrDefault(productId) - before.GetValueOrDefault(productId);
            if (delta == 0) continue;
            var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == productId && p.SellerId == seller.Id, ct);
            if (product?.StockQty is null) continue;

            product.StockQty -= delta;
            if (delta > 0 && product.StockQty <= OrderStockWarningLevel)
                _stockWarnings.Add(product.StockQty <= 0
                    ? $"⛔ {Formatters.Isolate(Formatters.ProductLabel(product))}: stock khatam ({product.StockQty})"
                    : $"⚠️ {Formatters.Isolate(Formatters.ProductLabel(product))}: sirf {product.StockQty} bache");
        }
    }

    /// <summary>
    /// The reply that refuses a save because tracked stock is below what the drafts order, or null when every tracked product has
    /// enough. Untracked products (StockQty null) never block. Lines are matched to products the same way the save does (id, else name).
    /// </summary>
    private async Task<string?> StockShortfallReplyAsync(Seller seller, IEnumerable<PendingOrderData> drafts, CancellationToken ct)
    {
        var wanted = new Dictionary<int, (Product Product, int Quantity)>();
        foreach (var item in drafts.SelectMany(d => d.Items))
        {
            var product = item.ProductId is { } pid
                ? await _db.Products.FirstOrDefaultAsync(p => p.SellerId == seller.Id && p.Id == pid, ct)
                : await _db.Products.FirstOrDefaultAsync(p => p.SellerId == seller.Id && p.Name == item.ProductName, ct);
            if (product?.StockQty is null) continue;
            wanted[product.Id] = (product, wanted.GetValueOrDefault(product.Id).Quantity + item.Quantity);
        }

        var short_ = wanted.Values.Where(w => w.Quantity > w.Product.StockQty).ToList();
        if (short_.Count == 0) return null;
        var lines = short_.Select(w => MessageTemplates.Get("order-flow.stockshort.line", Formatters.ProductLabel(w.Product), w.Product.StockQty!, w.Quantity));
        return MessageTemplates.Get("order-flow.stockshort", string.Join("\n", lines), short_[0].Product.Name);
    }

    private async Task FlushStockWarningsAsync(string phone, CancellationToken ct, IndustryProfile? shop = null)
    {
        if (_stockWarnings.Count == 0) return;
        var text = MessageTemplates.Get("stock.006", string.Join("\n", _stockWarnings.Distinct()), (shop ?? IndustryProfiles.General).MainName);
        _stockWarnings.Clear();
        await _sender.SendTextMessageAsync(phone, text, ct);
        await _db.SaveChangesAsync(ct);
    }

    private async Task HandleStockAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        var products = await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive).OrderBy(p => p.Id).ToListAsync(ct);
        if (cmd.Text is null && cmd.Text2 == "low")
        {
            var low = products.Where(p => p.StockQty is not null && p.StockQty <= LowStockThreshold).OrderBy(p => p.StockQty).ToList();
            if (low.Count == 0) { await ReplyAsync(seller, MessageTemplates.Get("stock.007", LowStockThreshold), ct); return; }
            await ReplyAsync(seller, MessageTemplates.Get("stock.008", low.Count, string.Join("\n", low.Select(p => $"{(p.StockQty <= 0 ? "⛔" : "⚠️")} {Formatters.Isolate(Formatters.ProductLabel(p))}: {p.StockQty}")), low[0].Name), ct);
            await SendRestockPickerAsync(seller, low, ct);
            return;
        }
        if (cmd.Text is null)
        {
            var tracked = products.Where(p => p.StockQty is not null).ToList();
            if (tracked.Count == 0)
            {
                await ReplyAsync(seller,
                    MessageTemplates.Get("stock.001", Industry(seller).MainName), ct);
                return;
            }
            var lines = tracked.Select(p => $"{(p.StockQty <= 0 ? "⛔" : p.StockQty <= LowStockThreshold ? "⚠️" : "✅")} {Formatters.Isolate(Formatters.ProductLabel(p))}: {p.StockQty}");
            await ReplyAsync(seller,
                // The how-to names one of the seller's own products, not the shop type's example (which may not be in the catalog).
                MessageTemplates.Get("stock.002", tracked.Count, string.Join("\n", lines), tracked[0].Name, tracked[0].Name, tracked[0].Name), ct);
            // "Maal aa gaya": tap the product, type how many.
            await SendRestockPickerAsync(seller, tracked, ct);
            return;
        }

        // "Lawn Suit" must pick the product labelled exactly that, not fail because "Lawn Suit (3 pc)" shares its name.
        var byLabel = products.Where(p => string.Equals(Formatters.ProductLabel(p), cmd.Text, StringComparison.OrdinalIgnoreCase)).ToList();
        var matches = byLabel.Count == 1 ? byLabel : products.Where(p => string.Equals(p.Name, cmd.Text, StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(Formatters.ProductLabel(p), cmd.Text, StringComparison.OrdinalIgnoreCase)).ToList();
        // "Atta 10kg" / "Pepsi 1.5L" as sellers type them are the listings shown as "Atta (10 kg)" / "Pepsi (1.5 L)".
        if (matches.Count == 0 && ProductVariants.MatchKey(cmd.Text) is { Length: > 0 } typedKey)
            matches = products.Where(p => ProductVariants.MatchKey(Formatters.ProductLabel(p)) == typedKey).ToList();
        // "Polo Shirt white" names one variant; the bare name lists them all below.
        if (matches.Count == 0 && ProductVariants.Find(products, cmd.Text) is { } variant) matches = new List<Product> { variant };
        if (matches.Count == 0)
            matches = products.Where(p => p.Name.Contains(cmd.Text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1)
        {
            await ReplyAsync(seller, matches.Count == 0
                ? MessageTemplates.Get("commands.026", cmd.Text)
                : MessageTemplates.Get("stock.005", cmd.Text, string.Join(", ", matches.Select(Formatters.ProductLabel))), ct);
            return;
        }

        var product = matches[0];
        switch (cmd.Text2)
        {
            case "off":
                product.StockQty = null;
                await ReplyAsync(seller, MessageTemplates.Get("stock.003", Formatters.ProductLabel(product)), ct);
                return;
            case "add":
                // "stock Shirt -5" takes stock away; it never goes below zero.
                product.StockQty = Math.Max(0, (product.StockQty ?? 0) + (int)cmd.Amount!.Value);
                break;
            default:
                product.StockQty = (int)cmd.Amount!.Value;
                break;
        }
        await ReplyAsync(seller, MessageTemplates.Get("stock.004", Formatters.ProductLabel(product), product.StockQty), ct);
    }
}

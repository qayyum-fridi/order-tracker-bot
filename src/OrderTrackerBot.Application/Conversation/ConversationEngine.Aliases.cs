using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;

namespace OrderTrackerBot.Application.Conversation;

// Seller-specific product aliases: a name the seller has told the bot is another name for one of their products ("lawn" = "Lawn Suit").
// Learned only from that explicit answer, scoped to the seller, and used only when the written name is not already a product, so what the seller
// writes always wins over a learned alias. Used when reading an order and when reading a price-list photo; typed "add product" lines never use it.
public partial class ConversationEngine
{
    private const int MaxAliasLength = 100;

    internal static string NormalizeAlias(string? name) => Regex.Replace((name ?? "").Trim(), @"\s+", " ").ToLowerInvariant();

    private async Task<Dictionary<string, int>> LoadAliasMapAsync(Seller seller, CancellationToken ct) =>
        (await _db.ProductAliases.AsNoTracking().Where(a => a.SellerId == seller.Id).ToListAsync(ct)).ToDictionary(a => a.Alias, a => a.ProductId);

    /// <summary>The seller said <paramref name="written"/> is another name for <paramref name="product"/>: remember it (a newer answer for the same name replaces the old one).</summary>
    private async Task LearnProductAliasAsync(Seller seller, string written, Product product, CancellationToken ct)
    {
        var alias = NormalizeAlias(written);
        if (alias.Length < 2 || alias.Length > MaxAliasLength || alias == NormalizeAlias(product.Name)) return;
        var row = await _db.ProductAliases.FirstOrDefaultAsync(a => a.SellerId == seller.Id && a.Alias == alias, ct);
        var now = DateTime.UtcNow;
        if (row is null) _db.ProductAliases.Add(new ProductAlias { SellerId = seller.Id, ProductId = product.Id, Alias = alias });
        else if (row.ProductId == product.Id) { row.ApprovedCount++; row.UpdatedAt = now; }
        else { row.ProductId = product.Id; row.ApprovedCount = 1; row.UpdatedAt = now; }
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Order items whose written name is not a product but is a learned alias get that product as their catalog match (the existing matcher then prices them).</summary>
    private async Task ApplyProductAliasesAsync(Seller seller, List<AiOrderDraft> orders, List<CatalogEntry> catalog, CancellationToken ct)
    {
        var aliases = await LoadAliasMapAsync(seller, ct);
        if (aliases.Count == 0) return;
        foreach (var order in orders)
            for (var i = 0; i < order.Items.Count; i++)
            {
                var item = order.Items[i];
                if (FindCatalogEntry(catalog, item.MatchedCatalogProductName ?? item.ProductName) is not null) continue;
                if (!aliases.TryGetValue(NormalizeAlias(item.ProductName), out var productId)) continue;
                if (catalog.FirstOrDefault(c => c.Product.Id == productId) is not { } entry) continue;
                order.Items[i] = new AiOrderItemDraft
                {
                    ProductName = item.ProductName, Quantity = item.Quantity, MatchedCatalogProductName = entry.Label,
                    StatedUnitPrice = item.StatedUnitPrice, InPacks = item.InPacks
                };
            }
    }

    /// <summary>Price-list rows named by a learned alias are renamed to the seller's product, so the list shows it as that product ("(update)") and the save reprices it instead of adding a duplicate.</summary>
    private async Task ApplyAliasesToReadingAsync(Seller seller, AiPictureReading? reading, CancellationToken ct)
    {
        if (reading is null || reading.Products.Count == 0) return;
        var aliases = await LoadAliasMapAsync(seller, ct);
        if (aliases.Count == 0) return;
        var products = await _db.Products.AsNoTracking().Where(p => p.SellerId == seller.Id && p.IsActive).ToListAsync(ct);
        foreach (var item in reading.Products)
        {
            if (item.Name is null || !aliases.TryGetValue(NormalizeAlias(item.Name), out var productId)) continue;
            if (products.Any(p => NormalizeAlias(p.Name) == NormalizeAlias(item.Name))) continue;
            if (products.FirstOrDefault(p => p.Id == productId) is { } target) item.Name = Formatters.ProductMatchLabel(target);
        }
    }
}

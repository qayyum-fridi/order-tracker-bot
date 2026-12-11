using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Semantics;
using OrderTrackerBot.Domain.Entities;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// Meaning-based fallback for product and customer names, used only after the exact and fuzzy matches found nothing and only with
/// <c>Features:SemanticMatching</c> on. Candidates are this seller's own products (with their saved aliases) and live customers.
/// </summary>
public partial class ConversationEngine
{
    private const int SemanticCustomerCandidates = 2000;

    /// <summary>A product whose label or saved alias means the same as the name: one product is taken, two or more become the choice list.</summary>
    private async Task<(Product? Product, List<Product> Variants)> SemanticProductMatchAsync(Seller seller, string name, List<Product> products, CancellationToken ct)
    {
        if (products.Count == 0) return (null, new List<Product>());
        var aliases = await _db.ProductAliases.AsNoTracking().Where(a => a.SellerId == seller.Id)
            .Select(a => new { a.ProductId, a.Alias }).ToListAsync(ct);
        // Each label remembers its product, so an alias and the product name can both lead to the same product.
        var labels = new List<(string Label, Product Product)>();
        foreach (var p in products) labels.Add((Formatters.ProductLabel(p), p));
        var byId = products.ToDictionary(p => p.Id);
        foreach (var a in aliases)
            if (byId.TryGetValue(a.ProductId, out var owner) && !string.IsNullOrWhiteSpace(a.Alias)) labels.Add((a.Alias, owner));

        var hit = await _semantics.MatchAsync(seller.Id, name, labels.Select(l => l.Label).ToList(), ct);
        var picked = hit.Indexes.Select(i => labels[i].Product).DistinctBy(p => p.Id).ToList();
        _logger?.LogInformation("Semantic product match: {Kind} score={Score:0.00}", hit.Kind, hit.Score);
        return hit.Kind switch
        {
            SemanticKind.Auto => (picked[0], new List<Product>()),
            SemanticKind.Choices when picked.Count > 1 => (null, picked),
            _ => (null, new List<Product>()),
        };
    }

    /// <summary>A live customer whose name means the same as the text. Only a confident single match is taken; a list of guesses is not offered for customers.</summary>
    private async Task<Customer?> SemanticCustomerMatchAsync(Seller seller, string text, CancellationToken ct)
    {
        var customers = await _db.Customers.AsNoTracking()
            .Where(c => c.SellerId == seller.Id && c.DeletedAt == null)
            .OrderByDescending(c => c.Id).Select(c => new { c.Id, c.Name })
            .Take(SemanticCustomerCandidates).ToListAsync(ct);
        if (customers.Count == 0) return null;

        var hit = await _semantics.MatchAsync(seller.Id, text, customers.Select(c => c.Name).ToList(), ct);
        _logger?.LogInformation("Semantic customer match: {Kind} score={Score:0.00}", hit.Kind, hit.Score);
        if (hit.Kind != SemanticKind.Auto) return null;
        var id = customers[hit.Indexes[0]].Id;
        return await SellerCustomers(seller).FirstOrDefaultAsync(c => c.Id == id, ct);
    }
}

using System.Globalization;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Vision;
using OrderTrackerBot.Domain.Entities;

namespace OrderTrackerBot.Application.Conversation;

public partial class ConversationEngine
{
    /// <summary>
    /// A photo the legacy reader could not place is read as a generic sheet. Customers, priced products and expense rows become the same typed
    /// commands a seller would send, parked behind YES. Orders and income rows are previewed but not saved from a photo.
    /// Null when no savable row came out of the sheet.
    /// </summary>
    internal static (List<string> Steps, string Preview)? PlanSheetSteps(AiDocumentReading reading, IReadOnlyList<ExistingProduct> existing)
    {
        var plan = DocumentConsolidator.Consolidate(reading, existing);
        var notSavedOrders = plan.Orders.Count;
        plan.Orders.Clear();
        var notSavedIncome = plan.Ledger.Count(l => l.Income);
        var steps = new List<string>();

        foreach (var c in plan.Customers)
        {
            if (c.Name is not { Length: >= 2 } name) continue;
            var parts = new List<string> { name };
            var place = string.Join(" ", new[] { c.Address, c.City }.Where(p => !string.IsNullOrWhiteSpace(p)));
            if (place.Length > 0) parts.Add(place);
            if (c.Phone is not null) parts.Add(c.Phone);
            var step = "customer add " + string.Join(", ", parts);
            if (CommandParser.TryParse(step)?.Kind == CommandKind.CustomerAdd) steps.Add(step);
        }

        // A product whose two price columns are not told apart has no SellingPrice yet: it is asked, not saved.
        var productLines = new List<string>();
        foreach (var p in plan.Products)
        {
            if (p.Name is null || p.SellingPrice is not { } price) continue;
            var line = $"{p.Name} - {price.ToString("0.##", CultureInfo.InvariantCulture)}"
                + (p.CostPrice is { } cost ? $", cost {cost.ToString("0.##", CultureInfo.InvariantCulture)}" : "")
                + (p.Category is { Length: >= 2 } category ? $", category {category}" : "");
            if (CommandParser.TryParseProductLine(line, out _)) productLines.Add(line);
        }
        if (productLines.Count > 0)
        {
            var step = string.Join("\n", productLines.Take(60));
            if (productLines.Count == 1 && CommandParser.TryParse(step)?.Kind != CommandKind.AddProduct) step = "add product: " + step;
            steps.Add(step);
        }

        foreach (var e in plan.Ledger)
        {
            if (e.Income || e.Amount is not { } amount || amount <= 0) continue;
            var step = $"expense {amount.ToString("0.##", CultureInfo.InvariantCulture)} {e.Description}".Trim();
            if (CommandParser.TryParse(step)?.Kind == CommandKind.Expense) steps.Add(step);
        }

        if (steps.Count == 0) return null;
        return (steps, DocumentPreviewBuilder.Build(plan, notSavedOrders, notSavedIncome));
    }

    /// <summary>Reads an unclassified photo as a generic sheet and parks its savable rows behind the YES preview. False when nothing was parked.</summary>
    private async Task<bool> TrySheetPreviewAsync(Seller seller, ConversationSession session, SessionContextData ctx, string fromPhoneNumber,
        (byte[] Bytes, string MimeType) media, CancellationToken ct)
    {
        if (!TryTakeUsage(seller, fromPhoneNumber, MediaKind.Image, out _, out _)) return false;
        var reading = await _ai.ReadDocumentAsync(new AiImageInput(media.Bytes, media.MimeType, null), ct);
        var catalog = reading is null ? null : await LoadCatalogAsync(seller, ct);
        var existing = catalog?.Select(c => new ExistingProduct(c.Product.Name, c.Product.Price)).ToList() ?? new List<ExistingProduct>();
        if (reading is null || PlanSheetSteps(reading, existing) is not { } sheet)
        {
            RefundUsage(fromPhoneNumber, MediaKind.Image);
            return false;
        }
        ctx.PendingPictureMediaIds = null;
        ctx.PendingPictureAt = null;
        await ParkPictureStepsAsync(seller, session, ctx, PictureLabels.Ledger, sheet.Steps, 0, ct, previewText: sheet.Preview);
        return true;
    }
}

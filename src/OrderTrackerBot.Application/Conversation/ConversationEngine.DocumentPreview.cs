using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Application.Vision;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// Limited document import from a photo: the generic read, consolidated and shown for YES. On YES only NEW products and customers are saved,
/// through the import save path. Orders, ledger lines and price updates are shown with a note and not saved yet.
/// </summary>
public partial class ConversationEngine
{
    /// <summary>Returns false when nothing could be offered (no read, or no new product or customer); the caller then asks the picture type as before.</summary>
    private async Task<bool> TryDocumentPreviewAsync(Seller seller, ConversationSession session, SessionContextData ctx, string fromPhoneNumber, AiImageInput image, CancellationToken ct)
    {
        // The read is a paid vision call, so it takes a usage like any other picture read.
        if (!TryTakeUsage(seller, fromPhoneNumber, MediaKind.Image, out _, out _)) return false;

        var reading = await _ai.ReadDocumentAsync(image, ct);
        if (reading is null) return false;

        var (plan, preview) = await BuildDocumentImportAsync(seller, reading, ct);
        if (!plan.HasNew) return false;

        // The read is kept in the session (as JSON) and the save re-checks the catalogue and customers on YES, like the file import does.
        ctx.PendingDocumentJson = JsonSerializer.Serialize(reading);
        ctx.ImportReturnState = session.State;
        SetState(session, ConversationState.AwaitingImportConfirmation);
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, preview, ImportConfirmButtons, ct);
        return true;
    }

    /// <summary>YES / NO for a document preview. Re-reads nothing: the saved read is consolidated again against the current data.</summary>
    private async Task HandleDocumentConfirmationAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var json = ctx.PendingDocumentJson;
        var returnState = ctx.ImportReturnState ?? ConversationState.Idle;
        ctx.PendingDocumentJson = null;
        ctx.ImportReturnState = null;
        SetState(session, returnState);

        var reading = json is null ? null : JsonSerializer.Deserialize<AiDocumentReading>(json);
        if (!CommandParser.IsAffirmative(message) || reading is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("import.010", returnState == ConversationState.Idle ? "" : " Jab chahein photo dobara bhej dein."), ct);
            return;
        }

        var (plan, _) = await BuildDocumentImportAsync(seller, reading, ct);
        if (!plan.HasNew)
        {
            await ReplyAsync(seller, MessageTemplates.Get("import.016"), ct);
            return;
        }

        await SaveImportPlanAsync(seller, plan, customers: true, products: true, ct);

        var done = new List<string>();
        if (plan.NewCustomers.Count > 0) done.Add($"👥 {plan.NewCustomers.Count} customers");
        if (plan.NewProducts.Count > 0) done.Add($"🛍️ {plan.NewProducts.Count} products");
        await ReplyAsync(seller, MessageTemplates.Get("import.011", string.Join(" · ", done)), ct);
    }

    /// <summary>Consolidates the read against the seller's catalogue and customers. Returns what will be saved, and the preview that shows exactly that.</summary>
    private async Task<(ImportPlan Plan, string Preview)> BuildDocumentImportAsync(Seller seller, AiDocumentReading reading, CancellationToken ct)
    {
        var products = await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive).ToListAsync(ct);
        var customers = await _db.Customers.Where(c => c.SellerId == seller.Id).Select(c => new { c.Name, c.Phone }).ToListAsync(ct);

        var consolidated = DocumentConsolidator.Consolidate(reading, products.Select(p => new ExistingProduct(p.Name, p.Price)).ToList());

        var knownPhones = customers.Where(c => c.Phone is not null).Select(c => c.Phone!).ToHashSet();
        var knownNames = customers.Select(c => DocumentNormalizer.NameKey(c.Name)).ToHashSet();

        var plan = new ImportPlan();
        var preview = new DocumentPlan { Date = consolidated.Date, DocumentTypes = consolidated.DocumentTypes };

        foreach (var c in consolidated.Customers)
        {
            if (c.Name is null || c.Phone is null) continue;   // a saved customer needs a name and a phone
            if (knownPhones.Contains(c.Phone) || knownNames.Contains(DocumentNormalizer.NameKey(c.Name))) { plan.ExistingCustomers++; continue; }
            plan.NewCustomers.Add(new Customer { SellerId = seller.Id, Name = c.Name, Phone = c.Phone, City = c.City, Address = c.Address });
            preview.Customers.Add(c);
        }

        foreach (var p in consolidated.Products)
        {
            // Price updates and unpriced rows are not saved in this version.
            if (!p.IsNew || p.Name is null || p.SellingPrice is null) continue;
            plan.NewProducts.Add(new Product
            {
                SellerId = seller.Id, Name = p.Name, Price = p.SellingPrice.Value, CostPrice = p.CostPrice,
                UnitType = "piece", UnitQty = 1, Category = p.Category, IsActive = true
            });
            preview.Products.Add(p);
        }

        preview.Questions.AddRange(consolidated.Questions);
        preview.Illegible.AddRange(consolidated.Illegible);

        var notes = new List<string>();
        if (consolidated.Orders.Count > 0) notes.Add($"📦 {consolidated.Orders.Count} order(s) abhi save nahi honge; pehle products aur customers save honge.");
        if (consolidated.Products.Any(p => p.IsUpdate)) notes.Add("🏷️ Price update abhi save nahi honge.");
        if (consolidated.Ledger.Count > 0) notes.Add("📒 Roznamcha ki entries abhi save nahi hongi.");

        var text = DocumentPreviewBuilder.Build(preview);
        if (notes.Count > 0) text = string.Join("\n", notes) + "\n\n" + text;
        return (plan, text);
    }
}

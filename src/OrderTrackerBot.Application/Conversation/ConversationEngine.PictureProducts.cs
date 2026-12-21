using System.Globalization;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// A product screenshot: every detail the picture shows (name, price, cost, stock, colour, size, SKU, category, and the
// other fields such as fabric or pieces) is shown as one product line per product, which the seller can correct and resend.
// Nothing is saved until the seller says YES. A corrected line sent instead is handled as a typed product line.
public partial class ConversationEngine
{
    internal const string PictureProductKind = "add_picture_product";
    private const string AutoSkuPrefix = "AUTO-";

    /// <summary>A block copied from a web page or a list (several lines, or long): its products are shown for YES like a screenshot.</summary>
    internal static bool IsPastedProductBlock(string message) => message.Count(c => c == '\n') >= 2 || message.Length > 250;

    /// <summary>The next code this shop gives a product without its own SKU: AUTO-00001, AUTO-00002 ...</summary>
    private async Task<string> NextAutoSkuAsync(Seller seller, CancellationToken ct)
    {
        var used = await _db.Products.Where(p => p.SellerId == seller.Id && p.Sku != null && p.Sku.StartsWith(AutoSkuPrefix)).Select(p => p.Sku!).ToListAsync(ct);
        var highest = used.Select(s => int.TryParse(s[AutoSkuPrefix.Length..], out var n) ? n : 0).DefaultIfEmpty(0).Max();
        return $"{AutoSkuPrefix}{highest + 1:D5}";
    }

    /// <param name="askVariant">False once the seller has answered the variant question, so it is not asked twice.</param>
    private async Task ProposeScreenshotProductsAsync(Seller seller, ConversationSession session, SessionContextData ctx, TurnAction action, CancellationToken ct,
        bool askVariant = true, bool checkDuplicate = true)
    {
        // A colour / size of a product the catalog already has under a shorter name ("3 PIECE EMBROIDERED KHADDAR SUIT", green, next to the shop's
        // "Khaddar Suit"): ask whether it is that product's variant, so it is not saved as an unrelated product.
        if (askVariant && action.Products.Count == 1 && !string.IsNullOrWhiteSpace(action.Products[0].Name) && action.Products[0].Price is not null
            && await TryAskVariantMatchAsync(seller, session, ctx, action, ct))
            return;
        if (action.Products.Any(p => string.IsNullOrWhiteSpace(p.Name)))
        {
            await ReplyAsync(seller, MessageTemplates.Get("picture-product.005"), ct);
            return;
        }
        var withoutPrice = action.Products.FirstOrDefault(p => p.Price is null);
        if (withoutPrice is not null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("picture-product.002", withoutPrice.Name), ct);
            return;
        }
        // One line per product; its sizes and colours are split into listings when the line is saved.
        var lines = action.Products.Select(ScreenshotProductLine).ToList();

        // A category the seller has not created yet is asked about in the same confirmation; YES creates it, then saves the products.
        var newCategories = new List<string>();
        foreach (var category in action.Products.Select(p => p.Attributes.TryGetValue("category", out var c) ? c.Trim() : "")
                     .Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            if (!await CategoryKnownAsync(seller, category, ct)) newCategories.Add(category);

        var question = newCategories.Count == 0 ? "" : MessageTemplates.Get("picture-product.006", string.Join(", ", newCategories)) + "\n\n";
        var duplicates = checkDuplicate && action.Products.Count == 1 ? await ScreenshotDuplicatesAsync(seller, action.Products[0], ct) : new List<Product>();
        if (duplicates.Count > 0)
        {
            ctx.ModelEdit = new ModelEditData { Kind = PictureDuplicateKind, Lines = lines, Field = string.Join("|", newCategories), ProductIds = duplicates.Select(p => p.Id).ToList() };
            SetState(session, ConversationState.AwaitingModelStatusConfirmation);
            var found = string.Join("\n", duplicates.Select(p => MessageTemplates.Get("picture-product.007", Formatters.ProductLabel(p),
                Formatters.Money(p.Price) + (p.StockQty is { } stock ? $", stock {stock}" : ""))));
            await AskPictureDuplicateAsync(seller, question + found + "\n\n" + MessageTemplates.Get("picture-product.008", string.Join("\n", lines)), ct);
            return;
        }
        ctx.ModelEdit = new ModelEditData { Kind = PictureProductKind, Lines = lines, Field = string.Join("|", newCategories) };
        SetState(session, ConversationState.AwaitingModelStatusConfirmation);
        // Said up front how many catalog entries YES creates, so the seller is not surprised by one row per size / colour.
        var variants = VariantPreview(lines);
        var body = variants is null
            ? MessageTemplates.Get("picture-product.001", string.Join("\n", lines))
            : MessageTemplates.Get("picture-product.013", variants, string.Join("\n", lines));
        await AskYesNoAsync(seller, question + body, ct);
    }

    /// <summary>"Kaftan (5 variants: XS, S, M, L, XL)" for each line that splits into several listings; null when none does.</summary>
    private static string? VariantPreview(IReadOnlyList<string> lines)
    {
        var notes = new List<string>();
        foreach (var line in lines)
        {
            if (CommandParser.TryParse(line)?.Product is not { } product) continue;
            var listings = ExpandSizes(product).ToList();
            if (listings.Count < 2) continue;
            var (_, labels) = VariantLabels(listings.Select(l => (l.Extras?.Size, l.Extras?.Color)).ToList());
            notes.Add((lines.Count > 1 ? $"{product.Name}: " : "") + $"{listings.Count} variants: {string.Join(", ", labels)}");
        }
        return notes.Count == 0 ? null : string.Join("; ", notes);
    }

    /// <summary>One typed product line: "Name - price, cost X, stock N, color C, sizes S/M/L, category G, fabric: F, site sku: K, ...".</summary>
    internal static string ScreenshotProductLine(AiNewProduct product)
    {
        var parts = new List<string>();
        if (product.Cost is { } cost) parts.Add($"cost {cost.ToString("0.##", CultureInfo.InvariantCulture)}");
        // The stock on the page is for all sizes and colours together, so it is not put on a variant's listing.
        if (product.Stock is { } stock && product.Sizes.Count == 0 && product.Colors.Count <= 1) parts.Add($"stock {stock}");
        if (product.Colors.Count > 0) parts.Add($"{(product.Colors.Count == 1 ? "color" : "colors")} {string.Join("/", product.Colors)}");
        if (product.Sizes.Count > 0) parts.Add($"{(product.Sizes.Count == 1 ? "size" : "sizes")} {string.Join("/", product.Sizes)}");
        foreach (var (key, value) in product.Attributes)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var name = key.Trim().ToLowerInvariant();
            if (name is "price" or "stock" or "cost" || (name is "color" or "colour" && product.Colors.Count > 0)) continue;
            if (name == "size" && product.Sizes.Count > 0) continue;
            parts.Add(name switch
            {
                "colour" => $"color {value.Trim()}",
                "size" or "category" => $"{name} {value.Trim()}",
                // Kept as a detail: a typed "sku" is the barcode, and every size of the product would then share one barcode.
                "sku" or "product id" => $"site sku: {value.Trim()}",
                _ => $"{key.Trim()}: {value.Trim()}",
            });
        }
        // " - " inside the name would split the price off the name when the line is read back: a space keeps the name whole.
        var displayName = string.Join(" ", product.Name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Replace(" - ", " ");
        // The price is the current one. If the page shows a crossed-out higher price, the lower one is saved and the old one is kept as a detail.
        var price = product.Price!.Value;
        var current = product.OldPrice is { } other ? Math.Min(price, other) : price;
        var crossedOut = product.OldPrice is { } other2 ? Math.Max(price, other2) : (decimal?)null;
        var head = $"{displayName} - {current.ToString("0.##", CultureInfo.InvariantCulture)}";
        if (crossedOut is { } old && old > current) parts.Insert(0, $"old price: {old.ToString("0.##", CultureInfo.InvariantCulture)}");
        return string.Join(", ", new[] { head }.Concat(parts));
    }

    internal const string PictureDuplicateKind = "add_picture_product_duplicate";

    // The duplicate question's taps. The engine matches these labels, so they stay in code.
    internal const string DuplicateUpdateTap = "🔄 Update karein";
    internal const string DuplicateSeparateTap = "➕ Alag product";
    internal const string DuplicateCancelTap = "❌ Cancel";

    /// <summary>"update" / "separate" / "cancel" for a tap or its typed word; null for anything else (a bare YES included).</summary>
    private static string? PictureDuplicateChoice(string message) => message.Trim().ToLowerInvariant() switch
    {
        var m when m == DuplicateUpdateTap.ToLowerInvariant() || m == "update" => "update",
        var m when m == DuplicateSeparateTap.ToLowerInvariant() || m == "alag" => "separate",
        var m when m == DuplicateCancelTap.ToLowerInvariant() || m == "cancel" => "cancel",
        _ => null,
    };

    private async Task AskPictureDuplicateAsync(Seller seller, string text, CancellationToken ct)
    {
        var body = text;
        if (text.Length > MaxButtonBodyLength)
        {
            await ReplyAsync(seller, text, ct);
            body = MessageTemplates.Get("picture-product.009");
        }
        _lastReply = body;
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, body, new[] { DuplicateUpdateTap, DuplicateSeparateTap, DuplicateCancelTap }, ct);
    }

    /// <summary>
    /// Active listings the screenshot's product already is: the same site SKU, or the same name. A same-name listing in another colour or size
    /// is a variant, not a duplicate.
    /// </summary>
    private async Task<List<Product>> ScreenshotDuplicatesAsync(Seller seller, AiNewProduct product, CancellationToken ct)
    {
        static bool IsSkuKey(string key) => key.Trim().ToLowerInvariant() is "sku" or "site sku" or "product id";
        var sku = product.Attributes.FirstOrDefault(a => IsSkuKey(a.Key) && !string.IsNullOrWhiteSpace(a.Value)).Value?.Trim();
        var key = DuplicateTitleKey(product.Name);
        var colors = product.Colors.Concat(product.Attributes.Where(a => a.Key.Trim().ToLowerInvariant() is "color" or "colour").Select(a => a.Value)).ToList();
        var sizes = product.Sizes.Concat(product.Attributes.Where(a => a.Key.Trim().ToLowerInvariant() is "size").Select(a => a.Value)).ToList();
        static bool Fits(string? listing, List<string> read) =>
            string.IsNullOrWhiteSpace(listing) || read.Count == 0 || read.Any(v => string.Equals(v.Trim(), listing.Trim(), StringComparison.OrdinalIgnoreCase));
        bool SameSku(Product p) => sku is not null
            && ProductAttributes(p).Where(a => IsSkuKey(a.Key)).Select(a => a.Value).Append(p.Sku).Append(p.Barcode)
                .Any(v => string.Equals(v?.Trim(), sku, StringComparison.OrdinalIgnoreCase));
        return (await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive).OrderBy(p => p.Id).ToListAsync(ct))
            .Where(p => SameSku(p) || (DuplicateTitleKey(p.Name) == key && Fits(p.Color, colors) && Fits(p.Size, sizes)))
            .Take(5).ToList();
    }

    /// <summary>
    /// The title a near-duplicate is matched on: lower case, dashes ignored, and a trailing "Suit" / "Set" dropped, so "Khaddar Suit" and
    /// "KHADDAR" are the same product. A title that is only that word keeps its full form.
    /// </summary>
    internal static string DuplicateTitleKey(string name)
    {
        var key = ListingNameKey(name);
        foreach (var suffix in new[] { " suit", " set" })
            if (key.EndsWith(suffix, StringComparison.Ordinal) && key.Length > suffix.Length) return key[..^suffix.Length];
        return key;
    }

    /// <summary>The answer to the duplicate warning. Only the update or the separate tap writes anything; a bare YES asks again.</summary>
    private async Task HandlePictureDuplicateAsync(Seller seller, ConversationSession session, SessionContextData ctx, ModelEditData edit, string message, CancellationToken ct)
    {
        switch (PictureDuplicateChoice(message))
        {
            case "update":
                await UpdateFromScreenshotAsync(seller, edit, ct);
                break;
            case "separate":
                await SaveScreenshotProductsAsync(seller, ctx, edit.Lines, edit.Field, ct, separate: true);
                break;
            case null when CommandParser.IsAffirmative(message):
                ctx.ModelEdit = edit;
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskPictureDuplicateAsync(seller, MessageTemplates.Get("picture-product.009"), ct);
                break;
            default:
                await ReplyAsync(seller, MessageTemplates.Get("picture-product.003"), ct);
                break;
        }
    }

    /// <summary>Price and details from the screenshot, applied by id to the listings the warning named. Never creates a product or changes a listing's name, colour or size.</summary>
    private async Task UpdateFromScreenshotAsync(Seller seller, ModelEditData edit, CancellationToken ct)
    {
        var line = edit.Lines.Single();
        if (CommandParser.TryParse(line) is not { Kind: CommandKind.AddProduct, Product: { } parsed })
        {
            await ReplyAsync(seller, MessageTemplates.Get("picture-product.004", line), ct);
            return;
        }
        var targets = await _db.Products.Where(p => edit.ProductIds.Contains(p.Id) && p.SellerId == seller.Id && p.IsActive).OrderBy(p => p.Id).ToListAsync(ct);
        if (targets.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("picture-product.011"), ct);
            return;
        }
        foreach (var category in (edit.Field ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
            await HandleCreateCategoryAsync(seller, category, ct);
        var extras = parsed.Extras is { } read ? read with { Color = null, Size = null, ColorList = null, SizeList = null } : null;
        foreach (var target in targets)
        {
            target.Price = parsed.Price;
            ApplyProductExtras(target, extras);
        }
        await _db.SaveChangesAsync(ct);
        await ReplyAsync(seller, MessageTemplates.Get("picture-product.010",
            string.Join("\n", targets.Select(p => $"• {Formatters.ProductLabel(p)} - {Formatters.Money(p.Price)}{ProductDetailsText(p)}"))), ct);
    }

    /// <summary>"Khaddar Suit (2)": the first numbered form of the name no listing has, so a separate product is not merged into the old one by the upsert.</summary>
    private async Task<ProductLine> AsSeparateProductAsync(Seller seller, ProductLine line, CancellationToken ct)
    {
        var name = line.Name;
        for (var n = 2; (await SameNameListingsAsync(seller, name, line.UnitType, line.UnitQty, ct)).Count > 0; n++)
            name = $"{line.Name} ({n})";
        return line with { Name = name };
    }

    private async Task SaveScreenshotProductsAsync(Seller seller, SessionContextData ctx, IReadOnlyList<string> lines, string? newCategories, CancellationToken ct,
        bool separate = false)
    {
        foreach (var category in (newCategories ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
            await HandleCreateCategoryAsync(seller, category, ct);
        var listings = new List<ProductLine>();
        foreach (var line in lines)
        {
            var parsed = CommandParser.TryParse(line);
            if (parsed?.Kind != CommandKind.AddProduct)
            {
                await ReplyAsync(seller, MessageTemplates.Get("picture-product.004", line), ct);
                continue;
            }
            listings.AddRange(ExpandSizes(separate ? await AsSeparateProductAsync(seller, parsed.Product!, ct) : parsed.Product!));
        }
        // One listing: the usual single-product reply with its next-step buttons.
        if (listings.Count == 1)
        {
            await HandleAddProductAsync(seller, new ParsedCommand { Kind = CommandKind.AddProduct, Product = listings[0] }, ct);
            return;
        }
        // Several listings (variants, or several products): their replies are collected and sent as ONE message.
        var batch = new List<string>();
        var added = new List<Product>();
        foreach (var listing in listings)
            await HandleAddProductAsync(seller, new ParsedCommand { Kind = CommandKind.AddProduct, Product = listing }, ct, batch, offerNext: false, newlySaved: added);
        await ReplySavedListingsAsync(seller, batch, added, ct);
    }

    /// <summary>
    /// One reply for the listings a YES saved. Variants of one product get a single summary ("Kaftan ke 5 variants (XS, S, M, L, XL) add ho gaye");
    /// anything mixed gets the plain list. Updated listings, which have their own note, keep the plain list.
    /// </summary>
    private async Task ReplySavedListingsAsync(Seller seller, List<string> batch, List<Product> added, CancellationToken ct)
    {
        if (batch.Count == 0) return;
        var sameProduct = added.Count > 1 && added.Count == batch.Count
            && added.All(p => DuplicateTitleKey(p.Name) == DuplicateTitleKey(added[0].Name));
        if (sameProduct)
        {
            var first = added[0];
            var (shared, labels) = VariantLabels(added.Select(p => (p.Size, p.Color)).ToList());
            var name = shared is null ? first.Name : $"{first.Name} ({shared})";
            var price = added.Select(p => p.Price).Distinct().Count() == 1
                ? Formatters.Money(first.Price)
                : $"{Formatters.Money(added.Min(p => p.Price))} - {Formatters.Money(added.Max(p => p.Price))}";
            await ReplyAsync(seller, MessageTemplates.Get("picture-product.012", name, added.Count, string.Join(", ", labels),
                $"Price: {price}{ProductDetailsText(first)}"), ct);
            return;
        }
        await ReplyAsync(seller, MessageTemplates.Get("commands.018", batch.Count, string.Join("\n", batch), Industry(seller).SimpleProduct), ct);
    }
}

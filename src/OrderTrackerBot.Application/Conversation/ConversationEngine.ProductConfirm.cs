using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// A product line is shown back to the seller (name, colour, price, stock) and saved only after YES.
// Off when Features:ProductConfirmation is false (unit tests keep the direct save).
public partial class ConversationEngine
{
    // One or more product lines (typed, or spoken and read by the AI) are shown back; they are saved together on YES.
    private async Task AskProductConfirmationAsync(Seller seller, SessionContextData ctx, IReadOnlyList<ProductLine> given, CancellationToken ct)
    {
        // "size S/M/L" is one product per size, same price: shown together, saved together on one YES.
        var lines = given.SelectMany(ExpandSizes).ToList();
        // A price of 0 is a slip, and a Rs.0 product would sell for free: ask for the price, show no Save screen.
        if (lines.Where(l => l.Price <= 0).Select(l => l.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } free)
        {
            ctx.PendingProductJson = null;
            await ReplyAsync(seller, MessageTemplates.Get("product.price.zero", string.Join(", ", free), free[0]), ct);
            return;
        }
        ctx.PendingProductJson = JsonSerializer.Serialize(lines);
        ctx.PendingProductAskedAt = _clock.GetUtcNow().UtcDateTime;
        var preview = lines.Count == 1
            ? MessageTemplates.Get("commands.050", string.Join("\n", await ProductPreviewRowsAsync(seller, lines[0], ct)))
            : MessageTemplates.Get("commands.052", string.Join("\n", lines.Select(l =>
                $"• {l.Name} - {Formatters.Money(l.Price)}" + (ProductPreviewDetails(l) is { Length: > 0 } d ? $" ({d})" : ""))));
        // One template per paragraph, so each is translated by its hand-written text.
        var body = preview + "\n\n" + MessageTemplates.Get("product.confirm.how");
        // Profit needs the cost: asked now, while the product is being added, not after the first order.
        var costAsk = lines.Any(l => l.Extras?.Cost is null) ? MessageTemplates.Get("product.cost.ask") : null;
        // It goes under the preview unless a long batch leaves no room in a button message (1024 characters).
        if (costAsk is not null && body.Length + costAsk.Length + 2 <= 1024)
        {
            body += "\n\n" + costAsk;
            costAsk = null;
        }
        _lastReply = body;
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, body, new[] { "✅ Save", "❌ Cancel" }, ct);
        if (costAsk is not null) await ReplyAsync(seller, costAsk, ct);
    }

    /// <summary>
    /// "Pehle product ko save karna hai" with no card open: the product the seller typed or dictated a moment ago and never saved. Looks at the last few
    /// inbound messages from the past two hours; takes the newest one whose every line is a product line and whose names are not in the catalog yet
    /// (so a product that was already saved, or cancelled and re-added, is not offered again). Null when there is none.
    /// </summary>
    private async Task<List<ProductLine>?> RecentUnsavedProductLinesAsync(Seller seller, CancellationToken ct)
    {
        var since = _clock.GetUtcNow().UtcDateTime.AddHours(-2);
        var texts = await _db.MessageLogs.AsNoTracking()
            .Where(m => m.Phone == seller.WhatsAppPhoneNumber && m.Direction == "inbound" && m.CreatedAt >= since)
            .OrderByDescending(m => m.Id).Take(8).Select(m => m.RawText).ToListAsync(ct);
        if (texts.Count == 0) return null;
        var saved = (await _db.Products.AsNoTracking().Where(p => p.SellerId == seller.Id).Select(p => p.Name).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var text in texts)
        {
            // A voice note is logged as "[voice <id>] <transcript>".
            var body = System.Text.RegularExpressions.Regex.Replace(text, @"^\[voice [^\]]*\]\s*", "");
            var rows = body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var lines = new List<ProductLine>();
            foreach (var row in rows)
            {
                if (!CommandParser.TryParseProductLine(row, out ProductLine? line) || line is null) { lines.Clear(); break; }
                lines.Add(line);
            }
            if (lines.Count > 0 && lines.Count <= 10 && lines.All(l => !saved.Contains(l.Name.Trim()))) return lines;
        }
        return null;
    }

    private static readonly System.Text.RegularExpressions.Regex SizeListSplit = new(@"\s*(?:/|,|\+|&|\band\b|\baur\b|\s)\s*",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>"Kurta - 2200, size S/M/L" (or "S M L", "S, M aur L"): the same product once per size. A single size, or a long word, stays one line.</summary>
    internal static IEnumerable<ProductLine> ExpandSizes(ProductLine line)
    {
        // "size S/M/L" / "colors red/blue" are already lists from the parser: one listing per combination (stock is left off a split set).
        if (line.Extras is { } e && (e.SizeList is { Count: > 1 } || e.ColorList is { Count: > 1 }))
            // Stock typed on the line ("stock 10") is each size's count; the preview shows it per size before YES.
            return VariantLines(line.Name, line.Price, e).Select(v => v with
            {
                UnitType = line.UnitType, UnitQty = line.UnitQty,
                Extras = e.Stock is { } each && v.Extras is { } ve ? ve with { Stock = each } : v.Extras
            });
        if (line.Extras?.Size is not { } size) return new[] { line };
        var sizes = SizeListSplit.Split(size.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (sizes.Count < 2 || sizes.Any(s => s.Length > 5)) return new[] { line };
        return sizes.Select(s => line with { Extras = line.Extras with { Size = s } }); // the typed stock, if any, is each size's count
    }

    // "cost 1400" / "cost: 1,400" / "lagat 1400" while a product waits for YES: its cost price.
    private static readonly System.Text.RegularExpressions.Regex PendingCost = new(@"^(?:cost|lagat|laagat|kharid|khareed|purchase)(?:\s+price)?\s*[:=-]?\s*(?:rs\.?\s*)?(?<c>\d{1,3}(?:,\d{3})+|\d{1,7})$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    // "price 3800" / "qeemat 3,800" / "stock 20" / "maal 20" / "tadaad 20" / "20 adad hain" while a product waits for YES: the corrected price or stock count.
    internal static readonly System.Text.RegularExpressions.Regex PendingPriceOrStock = new(
        @"^(?:(?:(?<price>price|qeemat|keemat|qimat|rate|dam)|(?<stock>stock|qty|quantity|maal|tadaad|tadad|تعداد))(?:\s*[:=]\s*|\s*-\s+|\s+)(?:rs\.?\s*)?(?<n>\d{1,3}(?:,\d{3})+|\d{1,7})|(?<n>\d{1,7})\s*(?<stock>adad|عدد)(?:\s+(?:hain|hai|ہیں|ہے))?)[.!۔]*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    // Every fact that will be saved is shown (cost and category included); a fact the seller did not give is left out, not shown as "-".
    /// <summary>The name with its pack ("Atta (10 kg)", "Sugar (1 kg)"), as it will be listed: the seller sees what the price is for before saving.</summary>
    private static string PreviewName(ProductLine line) =>
        Formatters.ProductLabel(new Product { Name = line.Name, UnitType = line.UnitType, UnitQty = line.UnitQty });

    private static List<string> ProductPreviewRows(ProductLine line)
    {
        var rows = new List<string> { MessageTemplates.Get("product.row.name", PreviewName(line)), MessageTemplates.Get("product.row.price", Formatters.Money(line.Price)) };
        var e = line.Extras;
        if (e?.Cost is { } cost)
        {
            rows.Add(MessageTemplates.Get("product.row.cost", Formatters.Money(cost)));
            if (line.Price > 0)
                rows.Add(cost > line.Price
                    ? MessageTemplates.Get("product.row.loss", Formatters.Money(cost - line.Price))
                    : MessageTemplates.Get("product.row.profit", Formatters.Money(line.Price - cost)));
        }
        if (e?.Category is { } category) rows.Add(MessageTemplates.Get("product.row.category", category));
        if (e?.Size is { } size) rows.Add(MessageTemplates.Get("product.row.size", size));
        if (e?.Color is { } color) rows.Add(MessageTemplates.Get("product.row.color", color));
        if (e?.Stock is { } stock) rows.Add(MessageTemplates.Get("product.row.stock", stock));
        // Other "name: value" details, such as "supplier: Shah Alam", are shown too so the seller can see they were kept.
        // "vendor" is the stored name for "supplier" (CommandParser folds the words), so show the word the seller typed.
        if (e?.Attributes is { } attributes)
            foreach (var (key, value) in attributes.Where(a => a.Key.Length > 0))
                rows.Add($"• {(key == "vendor" ? "Supplier" : char.ToUpperInvariant(key[0]) + key[1..])}: {value}");
        return rows;
    }

    // Says whether the product is new or already in the catalog, with the price that will change. Uses the save's own matcher
    // (name + pack, then size / colour), so a new colour of an existing product is a new variant, not an update.
    private async Task<List<string>> ProductPreviewRowsAsync(Seller seller, ProductLine line, CancellationToken ct)
    {
        var rows = ProductPreviewRows(line);
        var variants = await SameNameListingsAsync(seller, line.Name, line.UnitType, line.UnitQty, ct);
        var (existing, ambiguous) = ProductVariants.MatchListing(variants, line.Extras?.Size, line.Extras?.Color);
        var note = ambiguous ? MessageTemplates.Get("product.note.ambiguous")
            : existing is null ? (variants.Count == 0 ? null : MessageTemplates.Get("product.note.variant"))
            : existing.Price != line.Price ? MessageTemplates.Get("product.note.price", Formatters.Money(existing.Price), Formatters.Money(line.Price))
            : MessageTemplates.Get(line.Extras is null ? "product.note.same" : "product.note.details", Formatters.Money(existing.Price));
        if (note is not null) rows.Insert(0, note);
        return rows;
    }

    private static string ProductPreviewDetails(ProductLine line)
    {
        var e = line.Extras;
        var parts = new List<string>();
        if (e?.Cost is { } cost) parts.Add($"cost {Formatters.Money(cost)}");
        if (e?.Category is { } category) parts.Add($"category: {category}");
        if (e?.Size is { } size) parts.Add($"size: {size}");
        if (e?.Color is { } color) parts.Add($"rang: {color}");
        if (e?.Stock is { } stock) parts.Add($"stock: {stock}");
        return string.Join(", ", parts);
    }

    // Runs before any other handling while products wait: YES saves them, NO drops them, a command or a new request drops them and runs as usual.
    // Agreement ("theek hai") and small talk save nothing and keep them.
    private async Task<bool> TryHandlePendingProductAsync(Seller seller, SessionContextData ctx, string message, CancellationToken ct)
    {
        if (ctx.PendingProductJson is null) return false;
        var pending = JsonSerializer.Deserialize<List<ProductLine>>(ctx.PendingProductJson);
        ctx.PendingProductJson = null;
        if (pending is null || pending.Count == 0) return false;
        // The preview's ✅ Save / ❌ Cancel buttons arrive as their labels; they mean yes / no, the same as typing them.
        var answer = Array.IndexOf(ConfirmButtonLabels, message.Trim()) switch
        {
            0 => ConfirmButtonCommands[0],
            2 => ConfirmButtonCommands[2],
            _ => message
        };
        // A variant choice is open: a number or the full variant name picks it, then the product is shown again for YES.
        if (ctx.PendingVariantJson is { } variantJson)
        {
            ctx.PendingVariantJson = null;
            var choice = JsonSerializer.Deserialize<PendingVariantChoice>(variantJson);
            if (choice is not null && choice.LineIndex < pending.Count)
            {
                var typed = answer.Trim().TrimEnd('.');
                var option = int.TryParse(typed, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
                    && number >= 1 && number <= choice.Options.Count ? choice.Options[number - 1]
                    : choice.Options.FirstOrDefault(o => string.Equals(o.Label, typed, StringComparison.OrdinalIgnoreCase));
                if (option is not null)
                {
                    var line = pending[choice.LineIndex];
                    pending[choice.LineIndex] = line with { Extras = (line.Extras ?? new ProductExtras(null, null, null, null, null, null, null)) with { Size = option.Size, Color = option.Color } };
                    await AskProductConfirmationAsync(seller, ctx, pending, ct);
                    return true;
                }
                // An out-of-range number keeps the choice open. YES re-offers it below; no / Cancel / any other message drops the product as before.
                if (number > 0 || (typed.Length > 0 && typed.All(char.IsDigit)))
                {
                    ctx.PendingVariantJson = variantJson;
                    ctx.PendingProductJson = JsonSerializer.Serialize(pending);
                    await ReplyAsync(seller, MessageTemplates.Get("variants.003", choice.Options.Count), ct);
                    return true;
                }
            }
        }
        if (CommandParser.IsAffirmative(answer) || CommandParser.ProductSaveYes.IsMatch(answer.Trim()))
        {
            // Same window as an order draft: a late "yes" saves nothing.
            if (!DraftConfirmation.IsFresh(ctx.PendingProductAskedAt, _clock.GetUtcNow().UtcDateTime))
            {
                await ReplyAsync(seller, MessageTemplates.Get("product.pending.expired", string.Join(", ", pending.Select(p => p.Name))), ct);
                return true;
            }
            // A line whose name is shared by several variants and names none is not saved blindly: the variants are offered as choices first.
            if (await TryAskVariantChoiceAsync(seller, ctx, pending, ct)) return true;
            var batch = new List<SavedListing>();
            var notes = await HoldRepliesAsync(async () =>
            {
                foreach (var line in pending)
                    await HandleAddProductAsync(seller, new ParsedCommand { Kind = CommandKind.AddProduct, Text = line.Name, Amount = line.Price, Product = line }, ct, batch);
            });
            // Different products are one list; one product (alone or in several variants) has its own confirmation.
            if (batch.Count > 1 && (batch.Any(b => b.Existing is not null) || batch.Select(b => ListingGroup(b.Product)).Distinct().Count() > 1))
            {
                notes.Insert(0, MessageTemplates.Get("commands.018", batch.Count, string.Join("\n", batch.Select(b => b.Row)), Industry(seller).SimpleProduct));
                if (CounterTip(seller, batch) is { } tip) notes.Add(tip);
                await ReplyAsync(seller, string.Join("\n\n", notes.Distinct()), ct);
            }
            else await SendSavedListingsAsync(seller, batch, ct, after: notes.Distinct());
            // Products are being added after "Add product": the next plain line is the next product, until the seller sends something else.
            if (ctx.ProductChain)
            {
                ctx.TapJob = "product";
                if (!_productSavedWithButtons) await ReplyAsync(seller, MessageTemplates.Get("tapflow.product.more"), ct);
            }
            await RepromptAfterSetupProductAsync(seller, ct);
            return true;
        }
        // "cost 1400" before Save: the cost price of the waiting product(s), shown again for YES.
        if (PendingCost.Match(message.Trim()) is { Success: true } costMatch)
        {
            var cost = decimal.Parse(costMatch.Groups["c"].Value.Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture);
            var withCost = pending.Select(l => l with { Extras = (l.Extras ?? new ProductExtras(null, null, null, null, null, null, null)) with { Cost = cost } }).ToList();
            await AskProductConfirmationAsync(seller, ctx, withCost, ct);
            return true;
        }
        // "price 3800" / "stock 20" before Save: one product (or one product in several sizes) gets the new price / count, shown again for YES.
        // A price of 0 is no correction; several different products would make "which one?" a guess, so they are left as they are.
        if (PendingPriceOrStock.Match(message.Trim()) is { Success: true } factMatch
            && pending.Select(l => l.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
        {
            var number = decimal.Parse(factMatch.Groups["n"].Value.Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture);
            if (factMatch.Groups["price"].Success && number > 0)
            {
                await AskProductConfirmationAsync(seller, ctx, pending.Select(l => l with { Price = number }).ToList(), ct);
                return true;
            }
            if (factMatch.Groups["stock"].Success && number <= int.MaxValue)
            {
                await AskProductConfirmationAsync(seller, ctx, pending.Select(l => l with
                {
                    Extras = (l.Extras ?? new ProductExtras(null, null, null, null, null, null, null)) with { Stock = (int)number }
                }).ToList(), ct);
                return true;
            }
        }
        // "cancel" is the Cancel button's word; the plain "no" pattern does not include it, so it is read as a no here.
        if (CommandParser.IsNegative(answer) || answer.Trim().Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.051"), ct);
            await RepromptAfterSetupProductAsync(seller, ct);
            return true;
        }
        // A correction to the waiting product ("category is Summer Wear", "variants Excel mein hain") is applied and shown again,
        // not read as a new product. Anything else still drops the waiting product, as before.
        if (pending.Count == 1 && ProductCorrectionOf(message) is { } correction)
        {
            var line = pending[0];
            if (correction.Category is not null)
                line = line with { Extras = (line.Extras ?? new ProductExtras(null, null, null, null, null, null, null)) with { Category = correction.Category } };
            await AskProductConfirmationAsync(seller, ctx, new[] { line }, ct);
            if (correction.VariantsInSheet) await ReplyAsync(seller, MessageTemplates.Get("commands.054"), ct);
            return true;
        }
        // "ok", "theek hai" or a thumb is neither a yes nor a no: the product keeps waiting and is shown again.
        if (CommandParser.IsProductAgreement(answer) && seller.Session!.State is ConversationState.Idle or ConversationState.OnboardingAddProduct)
        {
            await ShowPendingProductAgainAsync(seller, ctx, pending, ct);
            return true;
        }
        // A yes / no in other words ("bilkul save kar dijiye", "is ko rehne dijiye"): read by the AI, which must quote words that are in the message.
        // The AI's yes is not the seller's: like at an order draft it saves nothing, the card is shown again with its Save button.
        ctx.PendingProductJson = JsonSerializer.Serialize(pending); // the reader and the situation text it sends need the waiting product
        var read = await TryReadYesNoAsync(seller, seller.Session!, ctx, message, ct);
        if (read == "yes")
        {
            await ShowPendingProductAgainAsync(seller, ctx, pending, ct);
            return true;
        }
        // A model-read "no" is a guess: ask before dropping. So is a rejection the understanding call finds in other words.
        if (read == "no")
        {
            await AskBeforeDiscardAsync(seller, seller.Session!.State, ctx, ct);
            return true;
        }
        if (await TryUnderstandTypedAsync(seller, seller.Session!, ctx, message, ct)) return true;
        // A read that was cut off (time ran out, the turn was cancelled) says nothing about the card: it stays open, never dropped for a failure.
        ct.ThrowIfCancellationRequested();
        // Small talk ("kal mausam kaisa hai") is no answer and no request: the card stays. Taps (emoji labels) and anything with a figure run as usual.
        if (seller.Session!.State == ConversationState.Idle && message.Trim() is { Length: > 0 } words && char.IsLetter(words[0]) && !words.Any(char.IsDigit)
            && !words.Contains('\n') && !FailedCorrection.IsMatch(words) && CommandParser.TryParse(words) is null)
        {
            await ShowPendingProductAgainAsync(seller, ctx, pending, ct);
            return true;
        }
        ctx.PendingProductJson = null;
        // Anything else drops the waiting product: say so, so a later "yes" is not taken for a save. A new product line shows its own preview instead.
        if (CommandParser.TryParse(message) is not { Kind: CommandKind.AddProduct })
            await ReplyAsync(seller, MessageTemplates.Get("product.pending.dropped", string.Join(", ", pending.Select(p => p.Name))), ct);
        return false;
    }

    // "price abc": a correction that could not be read. The card is not kept, so a later "yes" cannot save the figure the seller wanted to change.
    private static readonly System.Text.RegularExpressions.Regex FailedCorrection = new(
        @"^(?:price|qeemat|qimat|rate|cost|stock|maal|tad+a+d)\b|^(?:قیمت|ریٹ|اسٹاک|تعداد)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The waiting product card once more, on the same clock: showing it again does not extend the time to confirm.</summary>
    private async Task ShowPendingProductAgainAsync(Seller seller, SessionContextData ctx, IReadOnlyList<ProductLine> pending, CancellationToken ct)
    {
        var askedAt = ctx.PendingProductAskedAt;
        await AskProductConfirmationAsync(seller, ctx, pending, ct);
        ctx.PendingProductAskedAt = askedAt;
    }

    // A product answered during a setup question: that question is still open, so it is asked again. The product step has no question to repeat.
    private Task RepromptAfterSetupProductAsync(Seller seller, CancellationToken ct) =>
        seller.Session is { State: ConversationState.OnboardingBusinessName or ConversationState.OnboardingOptionalDetails or ConversationState.OnboardingIndustry } session
            ? RepromptOnboardingStepAsync(seller, session, null, ct)
            : Task.CompletedTask;

    internal sealed record PendingVariantOption(string Label, string? Size, string? Color);
    internal sealed record PendingVariantChoice(int LineIndex, List<PendingVariantOption> Options);

    // Offers the existing variants of the first line that names no size or colour and matches several listings. Returns false when nothing needs a choice.
    private async Task<bool> TryAskVariantChoiceAsync(Seller seller, SessionContextData ctx, List<ProductLine> pending, CancellationToken ct)
    {
        for (var i = 0; i < pending.Count; i++)
        {
            var line = pending[i];
            var sameName = await SameNameListingsAsync(seller, line.Name, line.UnitType, line.UnitQty, ct);
            var (_, ambiguous) = ProductVariants.MatchListing(sameName, line.Extras?.Size, line.Extras?.Color);
            if (!ambiguous) continue;
            var options = sameName.Select(p => new PendingVariantOption(Formatters.ProductMatchLabel(p), p.Size, p.Color)).ToList();
            ctx.PendingVariantJson = JsonSerializer.Serialize(new PendingVariantChoice(i, options));
            ctx.PendingProductJson = JsonSerializer.Serialize(pending);
            await SendChoicesAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("variants.002", line.Name),
                options.Take(9).Select((o, n) => new ChoiceOption(o.Label, (n + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList(), ct);
            return true;
        }
        return false;
    }

    // Context for the AI while a product waits for YES: a spoken correction to it (category, variants, price, stock) must come back as a
    // plain step for that product, so the model does not read the same product again as a new one. Null when none waits.
    internal static string? PendingProductSituation(SessionContextData ctx)
    {
        if (ctx.PendingProductJson is null) return null;
        var waiting = JsonSerializer.Deserialize<List<ProductLine>>(ctx.PendingProductJson);
        if (waiting is not { Count: > 0 }) return null;
        var described = string.Join("; ", waiting.Select(l =>
        {
            var e = l.Extras;
            var parts = new List<string> { $"name \"{l.Name}\"", $"price {l.Price}" };
            if (e?.Cost is { } cost) parts.Add($"cost {cost}");
            if (e?.Stock is { } stock) parts.Add($"stock {stock}");
            if (e?.Category is { } category) parts.Add($"category \"{category}\"");
            if (e?.Size is { } size) parts.Add($"size \"{size}\"");
            if (e?.Color is { } color) parts.Add($"colour \"{color}\"");
            return string.Join(", ", parts);
        }));
        return $"A product is waiting for the seller's YES and is NOT saved yet: {described}. " +
               "If the seller now corrects it, reply with one plain step for that same product, e.g. \"category Summer Wear\" or \"variants excel mein hain\" (variants in a sheet/Excel file), " +
               "or the new price/stock as \"<name> - <price>\". Never list that product again as a new product.";
    }

    // The category and/or "variants are in a sheet" from one message; null when the message is neither.
    private static (string? Category, bool VariantsInSheet)? ProductCorrectionOf(string message)
    {
        var category = CommandParser.ProductCategory.Match(message) is { Success: true } m
            ? System.Text.RegularExpressions.Regex.Replace(m.Groups["c"].Value.Trim(), @"\s+(?:hai|hain|ہے|ہیں)$", "")
            : null;
        var variants = VariantsInFile.IsMatch(message);
        return category is null && !variants ? null : (category, variants);
    }
}

using OrderTrackerBot.Application.Abstractions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using System.Text.RegularExpressions;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

public partial class ConversationEngine
{
    private static readonly string[] DefaultClarificationOptions =
    {
        "Naya order add karna chahte hain",
        "Kisi order ka status update karna chahte hain"
    };

    /// <summary>A sellable catalog listing plus its wholesale tiers; <see cref="Label"/> is what the AI sees and matches against.</summary>
    private sealed record CatalogEntry(Product Product, string Label, IReadOnlyList<PriceTier> Tiers);

    internal static readonly string NewProductButtonTitle = MessageTemplates.Get("order-flow.048");
    private const int ButtonTitleMax = 20;

    /// <summary>One tap per near-miss product, titled "Name Rs.1800" (cut to the 20 characters a button holds; the same text is what comes back on a tap).</summary>
    private static List<ProductSuggestion> BuildSuggestions(IReadOnlyList<CatalogEntry> catalog, IReadOnlyList<string> nearestLabels, int titleMax = ButtonTitleMax)
    {
        var result = new List<ProductSuggestion>();
        var names = DistinctiveNames(nearestLabels);
        for (var i = 0; i < nearestLabels.Count; i++)
        {
            var label = nearestLabels[i];
            var entry = catalog.FirstOrDefault(c => c.Label == label);
            if (entry is null) continue;
            var price = " Rs." + entry.Product.Price.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            var room = titleMax - price.Length;
            if (room < 4) continue;
            var name = ShortenProductName(names[i], room);
            var title = name + price;
            if (result.Any(r => r.Title == title)) continue;
            result.Add(new ProductSuggestion { Title = title, Label = label });
        }
        return result;
    }

    /// <summary>
    /// The name each button shows. Leading words that every label shares ("3 Piece - Embroidered") are dropped, so the words that tell the
    /// products apart survive the button's character cut. A label that is only the shared part keeps its full name, and so does one that would be
    /// left with just its size, colour or pack ("Lawn Suit (S)", never "(S)").
    /// </summary>
    internal static IReadOnlyList<string> DistinctiveNames(IReadOnlyList<string> labels)
    {
        var tokens = labels.Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        if (tokens.Count < 2) return labels.ToList();
        var minLength = tokens.Min(t => t.Length);
        var shared = 0;
        while (shared < minLength && tokens.All(t => string.Equals(t[shared], tokens[0][shared], StringComparison.OrdinalIgnoreCase))) shared++;
        return tokens.Select((t, i) => WithoutVariant(labels[i]).Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > shared
            ? string.Join(' ', t.Skip(shared)) : labels[i]).ToList();
    }

    // The end of a catalog label that is not its name: the size / colour in brackets and the pack ("(White, M)", "- 5kg", "- 2 dozen").
    private static readonly Regex LabelVariant = new(@"(?:\s+\([^()]*\))?(?:\s+-\s+\d+(?:\.\d+)?\s?\p{L}+)?$", RegexOptions.Compiled);

    private static string WithoutVariant(string label) => label[..LabelVariant.Match(label).Index];

    /// <summary>Cut to <paramref name="room"/> characters in the name, so the size or pack that tells two rows apart stays: "3 Piece Lawn… (S)".</summary>
    private static string ShortenProductName(string label, int room)
    {
        if (label.Length <= room) return label;
        var name = WithoutVariant(label);
        var variant = label[name.Length..];
        var left = room - variant.Length - 1;
        return variant.Length > 0 && left >= 3 ? name[..left].TrimEnd() + "…" + variant : label[..(room - 1)] + "…";
    }

    private async Task<List<CatalogEntry>> LoadCatalogAsync(Seller seller, CancellationToken ct)
    {
        var products = await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive).OrderBy(p => p.Id).ToListAsync(ct);
        var ids = products.Select(p => p.Id).ToList();
        var tiers = await _db.PriceTiers.Where(t => ids.Contains(t.ProductId)).ToListAsync(ct);
        var tiersByProduct = tiers.ToLookup(t => t.ProductId);
        return products.Select(p => new CatalogEntry(p, Formatters.ProductMatchLabel(p),
            tiersByProduct[p.Id].OrderBy(t => t.MinQty).ToList())).ToList();
    }

    private static AiAnalysisContext AiContext(Seller seller, List<CatalogEntry> catalog, SessionContextData? ctx = null, bool cancelUndo = false) => new()
    {
        BusinessName = seller.BusinessName ?? "",
        PreferredLanguage = seller.PreferredLanguage,
        CancelUndoIntents = cancelUndo,
        // Names the seller has since priced (typed "Name - price") are no longer waiting.
        PendingPriceProducts = ctx?.PendingPriceProducts?
            .Where(n => !catalog.Any(c => string.Equals(c.Product.Name, n, StringComparison.OrdinalIgnoreCase))).ToList()
            ?? new List<string>(),
        Catalog = catalog.Select(c => new AiCatalogItem
        {
            Name = c.Tiers.Count > 0 ? $"{c.Label} (sold per {c.Product.UnitType})" : c.Label,
            Price = c.Tiers.Count > 0 ? c.Tiers[0].PricePerUnit : c.Product.Price
        }).ToList()
    };

    private async Task HandleFreeformMessageAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        // A bare "cancel" / "stop" with nothing open is not a request the model should guess at ("Pakka nahi hua...": Orders dekhna / Order ki halat): say there is
        // nothing to cancel and how to cancel a saved order. Typed commands ("cancel 12") never reach here.
        if (session.State == ConversationState.Idle && seller.OnboardingComplete && message.Trim().Trim('.', '!').ToLowerInvariant() is "cancel" or "stop"
            && CommandParser.TryParse(message) is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.cancel.idle"), ct);
            return;
        }
        if (IsTapped(message))
        {
            await ReplyAsync(seller, MessageTemplates.Get("engine.001"), ct);
            return;
        }
        var catalog = await LoadCatalogAsync(seller, ct);
        if (!await ChargeAiTextAsync(seller, ct))
        {
            await ReplyAsync(seller, AiQuotaGuideText(seller), ct);
            return;
        }
        var analysis = await MeteredReadAsync(seller, () => Trace.AiAsync(() => _ai.AnalyzeMessageAsync(AiContext(seller, catalog, ctx, _features.AiCancelUndo), message, ct)),
            a => !a.AiUnavailable);
        // Features:AiCancelUndo: "cancel" / "undo" the reader picked are run through the intent router (its cancel asks YES, undo is the usual undo);
        // when the router does not place it, the message is treated as unclear, as before.
        if (_features.AiCancelUndo && analysis.Intent is "cancel_order" or "undo")
        {
            if (session.State == ConversationState.Idle && await TryRunRoutedIntentAsync(seller, session, ctx, message, ct)) return;
            analysis = new AiMessageAnalysis { Intent = "unclear", IsOrderAttempt = false, ClarificationQuestion = analysis.ClarificationQuestion };
        }
        // "Lawn Suit bech diya Sara ko" is a sale already made, not a new order: say how to record it, instead of a guess.
        if (!AiFirstActive && analysis.Intent == "unclear" && SaleVerbWords.IsMatch(message) && !SaleQuestionWords.IsMatch(message))
        {
            await ReplyAsync(seller, MessageTemplates.Get(IsOutOfMvp(CommandKind.WalkInSale) ? "sale-record.002" : "sale-record.001", Industry(seller).MainName), ct);
            return;
        }
        // "Hat 100 ka add karo, Polo ka price 600, phir Bilal ko 2 Hat": the order reader sees new products and would save them without the other tasks (seen live).
        // With the planner on, a message it reads as new products goes to the planner first; when the planner has nothing for it, the old path runs as before.
        if (_features.Agent && analysis.Intent == "add_products" && session.State == ConversationState.Idle && seller.OnboardingComplete
            && await TryPlanAgentAsync(seller, session, ctx, message, ct)) return;
        // The order reader found no order: the intent catalog may place it ("aaj kitna bika", "naya client hai"). Idle only: mid-flow replies belong to their step.
        if ((analysis.AiUnavailable || analysis.Intent is "unclear" or "off_topic") && analysis.Order is null && session.State == ConversationState.Idle)
        {
            if (await TryRunRoutedIntentAsync(seller, session, ctx, message, ct)) return;
            // The catalog did not place it either: the planner may (several tasks in one message, or "I will send them one by one").
            if (await TryPlanAgentAsync(seller, session, ctx, message, ct)) return;
            // The router was not sure: ask "do you mean ...?" with the command it guessed, before any keyword question.
            if (await TrySuggestAiGuessAsync(seller, session, ctx, message, ct)) return;
            await RecordUnplacedAsync(seller, "freeform_" + (analysis.Intent == "" ? "ai_unavailable" : analysis.Intent), message, analysis.Intent, null, ct);
            // Nothing placed it: offer the nearest catalog examples as taps (a model question, when the AI asked one, is kept).
            // A message that names a feature area keeps its own question (HandleAnalysisAsync asks which command).
            if (analysis.ClarificationQuestion is null && !TryKeywordClarification(message, out _, out _)
                && await TrySuggestWordFixAsync(seller, session, ctx, message, ct)) return;
            if (analysis.ClarificationQuestion is null && !TryKeywordClarification(message, out _, out _)
                && await TrySendMissChoicesAsync(seller, session, ctx, message, ct)) return;
        }
        TakeMoneyFromWords(analysis, message);
        await HandleAnalysisAsync(seller, session, ctx, analysis, catalog, fromScreenshot: false, ct, message);
    }

    /// <summary>The seller's own words beat the model: "delivery 300" / "1000 advance" in a single order is that order's delivery charge / advance.</summary>
    private static void TakeMoneyFromWords(AiMessageAnalysis analysis, string message)
    {
        if (analysis.Order is { } single && analysis.AdditionalOrders.Count == 0 && CommandParser.TryFindDeliveryInOrderText(message, out var delivery))
        {
            single.DeliveryCharge = delivery;
            single.DeliveryWrittenInText = true;
        }
        if (analysis.Order is { } one && analysis.AdditionalOrders.Count == 0 && CommandParser.TryFindAdvanceInOrderText(message, out var advance))
            one.AdvancePaid = advance;
    }

    // "aaj kitna bika", "kya becha?" are questions about sales, not a sale to record.
    private static readonly System.Text.RegularExpressions.Regex SaleQuestionWords = new(
        @"\?|\b(?:kitn[aeiy]\w*|kya|kab|kaun\w*|dikhao|dekho|batao|hisaab|report|summary|kaisi|kaisa|how\s+much|what)\b|کتنا|کتنی|کتنے|کیا|دکھاو|دیکھو|بتاو",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex SaleVerbWords = new(
        @"\b(?:bech\w*|bika|bikay\w*|bik\s+gaya|sold|becha)\b|بیچ\w*|بکا|بکے|بیچا",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex DiscountWords = new(
        @"discount|coupon|promo|voucher|offer|code|sale|رعایت|ڈسکاؤنٹ|ڈسکاونٹ|کوپن|آفر|کوڈ|چھوٹ",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex CategoryWords = new(
        @"categor|qism|kism|کیٹیگری|کیٹگری|کیٹیگریز|قسم|زمرہ",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private async Task HandleAnalysisAsync(Seller seller, ConversationSession session, SessionContextData ctx, AiMessageAnalysis analysis,
        List<CatalogEntry> catalog, bool fromScreenshot, CancellationToken ct, string? sourceText = null)
    {
        // A word that names a bot feature (discount, stock, expense...) is never small talk: ask which command was meant.
        if (analysis.Intent is "off_topic" or "unclear" && analysis.Order is null && analysis.ClarificationOptions.Count == 0
            && TryKeywordClarification(sourceText, out var keywordQuestion, out var keywordOptions))
        {
            await AskClarificationAsync(seller, session, ctx, keywordQuestion, keywordOptions, ct, sourceText);
            return;
        }

        if (analysis.Intent == "off_topic")
        {
            var opener = string.IsNullOrWhiteSpace(analysis.ClarificationQuestion) ? "😊" : $"😊 {analysis.ClarificationQuestion!.Trim()}";
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.001", opener), ct);
            return;
        }

        if (analysis.Intent == "create_discount")
        {
            // The model picks this for anything that starts "create ..." ("create category: Women Cloths"). Only a message that really talks
            // about a discount may open the discount flow, which would otherwise swallow the seller's next messages as a discount code.
            if (!AiFirstActive && !string.IsNullOrWhiteSpace(sourceText) && !DiscountWords.IsMatch(sourceText))
            {
                await ReplyAsync(seller, CategoryWords.IsMatch(sourceText)
                    ? MessageTemplates.Get("order-flow.032")
                    : MessageTemplates.Get("order-flow.033"), ct);
                return;
            }
            if (IsOutOfMvp(CommandKind.CreateDiscount))
            {
                await ReplyAsync(seller, MessageTemplates.Get("mvp.001"), ct);
                return;
            }

            SetState(session, ConversationState.AwaitingDiscountDetails);
            await ReplyAsync(seller, HowToText("discount"), ct);
            return;
        }

        if (analysis.Intent == "customer_feedback" && analysis.Feedback is { } feedback)
        {
            await SaveCustomerFeedbackAsync(seller, feedback, ct);
            return;
        }

        // A buyer's question is one the seller forwards with the buyer named ("Bilal ne poocha ..."). Without a named buyer it is the seller's own
        // question (how many orders, status): it goes on to the intent router instead of a reply draft for a customer.
        if (analysis.Intent == "support_query" && analysis.SupportQuery is { } supportQuery && !string.IsNullOrWhiteSpace(supportQuery.CustomerName))
        {
            await HandleForwardedQueryAsync(seller, session, ctx, supportQuery.CustomerName, supportQuery.Question, ct);
            return;
        }

        if (analysis.Intent == "add_products" && analysis.NewProducts.Count > 0)
        {
            await HandleNewProductsAsync(seller, ctx, analysis.NewProducts, sourceText, ct);
            return;
        }

        if (analysis.Intent == "add_customer" && analysis.NewCustomer is { } buyer)
        {
            await ReplyAsync(seller, await SaveNewCustomerAsync(seller, buyer, ct), ct);
            return;
        }

        if (!analysis.IsOrderAttempt || analysis.Order is null)
        {
            var options = analysis.ClarificationOptions.Count > 0 ? analysis.ClarificationOptions : DefaultClarificationOptions.ToList();
            var question = analysis.ClarificationQuestion ?? "Maaf kijiye, mujhe aapki baat samajh nahi aayi 🙏 Kya aap yeh kehna chahte hain:";
            if (analysis.ClarificationOptions.Count == 0 && TryKeywordClarification(sourceText, out var kwQuestion, out var kwOptions))
                (question, options) = (kwQuestion, kwOptions);
            LogNotUnderstood("ai-clarify", session.State, sourceText);
            ctx.ClarifiedText = sourceText;
            await AskClarificationAsync(seller, session, ctx, question, options, ct, sourceText);
            return;
        }

        // A zero, negative or absurd quantity from the reading is a misread, not a 1: say so instead of drafting a quantity the seller never wrote.
        var allOrders = new[] { analysis.Order }.Concat(analysis.AdditionalOrders).ToList();
        if (allOrders.SelectMany(o => o.Items).FirstOrDefault(i => i.Quantity is <= 0 or > MaxOrderQuantity) is { } badItem)
        {
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.badquantity", badItem.ProductName, badItem.Quantity, MaxOrderQuantity), ct);
            return;
        }

        await ApplyProductAliasesAsync(seller, allOrders, catalog, ct);
        await ApplySemanticItemMatchesAsync(seller, allOrders, catalog, ct);
        var aliases = await LoadAliasMapAsync(seller, ct);
        var drafts = allOrders.Select(d => BuildPendingOrder(d, catalog, fromScreenshot,
            item => SharedNameEntries(catalog, item, fromScreenshot ? null : sourceText, aliases))).ToList();
        if (sourceText is not null && drafts.Count > 0)
            drafts[0].Ignored.AddRange(ActionRisk.SelfCorrections(sourceText).Select(c => MessageTemplates.Get("order-notes.fixed", c.From, c.To)));

        // A screenshot sent while the phone was offline is the order of its send time, not of the later "yes" that saves it.
        var shotAt = RecordTimeUtc();
        if (fromScreenshot && shotAt < DateTime.UtcNow.AddMinutes(-1))
            foreach (var d in drafts) d.SoldAt ??= shotAt;

        // "2 dozen Lawn Suit" for a product sold per piece: say so instead of saving a quantity in a unit the product is not sold in (nothing is converted).
        if (sourceText is not null && UnitMismatchIn(sourceText, drafts, catalog) is var (mismatchName, ownUnit, saidUnit))
        {
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.unitmismatch", mismatchName, ownUnit, saidUnit), ct);
            return;
        }

        // "…, number abhi nahi hai / phone baad mein": a single order is saved without a phone instead of asking for one.
        if (drafts.Count == 1 && string.IsNullOrWhiteSpace(drafts[0].Phone) && sourceText is not null && PhoneNotYetInOrder.IsMatch(sourceText)) drafts[0].PhoneLater = true;

        // Screen 5d-7: after "lead 1 converted", the next single order is the one that lead turned into.
        if (ctx.ConvertingLeadId is { } convertingLeadId && drafts.Count == 1)
        {
            ctx.ConvertingLeadId = null;
            if (await _db.CommentLeads.FirstOrDefaultAsync(l => l.Id == convertingLeadId && l.SellerId == seller.Id, ct) is { } lead)
            {
                drafts[0].CommentLeadId = lead.Id;
                drafts[0].CommentLeadNumber = lead.Number;
                drafts[0].OrderSource ??= "instagram";
            }
        }

        if (drafts.Count > 1)
        {
            foreach (var d in drafts) await ApplyDiscountAsync(seller, d, ct);
            if (drafts.All(IsDraftComplete))
            {
                ctx.MultiOrders = drafts;
                SetState(session, ConversationState.AwaitingMultiOrderConfirmation);
                var lines = drafts.Select((d, i) => $"{i + 1}️⃣ {d.CustomerName} - {string.Join(" + ", d.Items.Select(ShortItem))} - {d.Phone}");
                await ReplyAsync(seller,
                    MessageTemplates.Get("order-flow.002", drafts.Count, string.Join("\n", lines), (drafts.Count == 2 ? "Dono" : "Sab")), ct);
                return;
            }

            ctx.PendingOrder = drafts[0];
            ctx.QueuedOrders = drafts.Skip(1).ToList();
            await ContinueResolvingDraftAsync(seller, session, ctx, ct);
            return;
        }

        if (analysis.IsAmbiguousItemGrouping && analysis.Order.Items.Count >= 2)
        {
            ctx.PendingOrder = drafts[0];
            SetState(session, ConversationState.AwaitingOrderGroupingChoice);
            await AskGroupingAsync(seller, MessageTemplates.Get("order-flow.003"), ct);
            return;
        }

        ctx.PendingOrder = drafts[0];
        await ContinueResolvingDraftAsync(seller, session, ctx, ct);
    }

    /// <summary>Largest quantity one order line may carry; the same cap walk-in sales and counter returns use.</summary>
    private const int MaxOrderQuantity = 999;

    /// <summary>Largest price accepted when the seller answers "price?" for a product the order named; the same cap walk-in sales use.</summary>
    private const decimal MaxProductPrice = 10_000_000m;

    private static bool IsDraftComplete(PendingOrderData d) =>
        !string.IsNullOrWhiteSpace(d.CustomerName) && (!string.IsNullOrWhiteSpace(d.Phone) || d.PhoneLater) && d.Items.Count > 0 && d.Items.All(i => i.UnitPrice >= 0);

    private static string ShortItem(PendingOrderItemData i) => $"{i.Quantity}x {Formatters.Isolate(i.ProductName)}";

    private static PendingOrderData BuildPendingOrder(AiOrderDraft draft, List<CatalogEntry> catalog, bool fromScreenshot,
        Func<AiOrderItemDraft, (string Said, List<CatalogEntry> Entries)?>? sharedName = null)
    {
        var pending = new PendingOrderData
        {
            CustomerName = draft.CustomerName,
            Phone = draft.Phone,
            Address = draft.Address,
            PaymentMethodText = draft.PaymentMethod,
            DiscountCode = draft.DiscountCode,
            OrderSource = draft.OrderSource,
            DeliveryCharge = draft.DeliveryCharge,
            TextDeliveryCharge = draft.DeliveryWrittenInText ? draft.DeliveryCharge : null,
            AdvancePaid = draft.AdvancePaid,
            FromScreenshot = fromScreenshot
        };

        foreach (var item in draft.Items)
        {
            var quantity = item.Quantity <= 0 ? 1 : item.Quantity;
            var stated = !fromScreenshot ? item.StatedUnitPrice : null;
            // "Polo Shirt" written while the catalog has it in white and black: the seller picks one (VariantChoice); the matcher never guesses.
            if (AmbiguousVariants(catalog, item.ProductName) is { Count: > 1 } variants)
            {
                pending.Items.Add(new PendingOrderItemData
                {
                    ProductName = item.ProductName, Quantity = quantity, UnitPrice = -1m,
                    VariantProductIds = variants.Select(v => v.Product.Id).ToList(), WrittenPrice = stated
                });
                continue;
            }
            // "1 Samsung" with A15 and A25 in the catalog: same question, whichever of them the model picked.
            if (sharedName?.Invoke(item) is { } several)
            {
                pending.Items.Add(new PendingOrderItemData
                {
                    ProductName = several.Said, Quantity = quantity, UnitPrice = -1m,
                    VariantProductIds = several.Entries.Select(v => v.Product.Id).ToList(), WrittenPrice = stated
                });
                continue;
            }
            // The owner's own words first; the model's meaning match only when it is sure.
            var entry = FindCatalogEntry(catalog, item.ProductName) ?? (item.TrustedMatch is { } trusted ? FindCatalogEntry(catalog, trusted) : null);
            var line = new PendingOrderItemData { ProductName = item.ProductName, Quantity = quantity, UnitPrice = -1m };
            if (entry is null && item.MatchConfidence is >= AiOrderItemDraft.AskMatch)
                line.MeantProducts = new[] { item.MatchedCatalogProductName, item.OtherCatalogProductName }
                    .Select(n => n is null ? null : FindCatalogEntry(catalog, n)?.Label).OfType<string>().Distinct().ToList();
            // "2 carton tel": the count is whole packs; the catalog entry turns it into pieces and the pack's rate. A price said with it is one pack's price.
            if (item.InPacks)
            {
                line.PackCount = quantity;
                line.PackStatedPrice = stated;
                stated = null;
            }
            if (entry is not null)
            {
                ApplyCatalogEntry(line, entry);
                if (!string.Equals(line.ProductName, item.ProductName, StringComparison.OrdinalIgnoreCase))
                    pending.Assumed.Add(MessageTemplates.Get("order-notes.match", item.ProductName, line.ProductName));
                // Only a plain per-piece listing is compared: a stated price for a kg / pack listing may mean the pack, the kg or the total.
                if (stated is { } price && line.UnitType == "piece" && line.UnitQty == 1)
                {
                    // ApplyBuyerPriceGroupAsync compares it again with the buyer's price once the buyer is known.
                    line.WrittenPrice = price;
                    if (Math.Abs(price - line.UnitPrice) >= 0.01m) line.StatedPrice = price;
                }
            }
            // Unknown product with a price written in the same line ("2 shirt 1500"): kept so the question can add the product with that price at once.
            else if (stated is > 0) line.WrittenPrice = stated;
            pending.Items.Add(line);
        }

        return pending;
    }

    private static CatalogEntry? FindCatalogEntry(List<CatalogEntry> catalog, string name)
    {
        var wanted = name.Trim();
        if (wanted.EndsWith(')') && wanted.Contains(" (sold per ")) wanted = wanted[..wanted.IndexOf(" (sold per ", StringComparison.Ordinal)];
        var byName = catalog.FirstOrDefault(c => string.Equals(c.Label, wanted, StringComparison.OrdinalIgnoreCase))
               ?? catalog.FirstOrDefault(c => string.Equals(c.Product.Name, wanted, StringComparison.OrdinalIgnoreCase));
        if (byName is not null) return byName;
        // "Chini 5 kg" names the product saved from "Chini 5 kg - 950" (name "Chini", pack 5 kg), when exactly one product has that name and pack.
        var sized = CommandParser.SplitUnit(wanted, 0m);
        if ((sized.UnitType != "piece" || sized.UnitQty != 1)
            && catalog.Where(c => string.Equals(c.Product.Name, sized.Name, StringComparison.OrdinalIgnoreCase)
                                  && c.Product.UnitType == sized.UnitType && c.Product.UnitQty == sized.UnitQty).ToList() is [var packed])
            return packed;
        // "Polo Shirt white" names the one variant that has that colour or size.
        if (catalog.Where(c => ProductVariants.NamesVariant(c.Product, wanted)).ToList() is [var named]) return named;
        // A design code or SKU typed in the order ("1203 x2", "KRT-001") names its product when exactly one product has it.
        var lower = wanted.ToLowerInvariant();
        var coded = catalog.Where(c => HasProductCode(c.Product, lower)).ToList();
        return coded.Count == 1 ? coded[0] : null;
    }

    /// <summary>The variants a typed product name could mean (see <see cref="ProductVariants.VariantsOf"/>), as catalog entries.</summary>
    private static List<CatalogEntry> AmbiguousVariants(List<CatalogEntry> catalog, string written)
    {
        var variants = ProductVariants.VariantsOf(catalog.Select(c => c.Product), written);
        return catalog.Where(c => variants.Any(v => v.Id == c.Product.Id)).ToList();
    }

    /// <summary>
    /// The products a line's words fit equally well, when the words are only the part of the name they share; null when they name one product.
    /// The model may return a full name the seller never said ("Samsung A15" for "1 Samsung"), so the seller's own message decides when there is one.
    /// A word the seller taught for a product (alias) is never asked about. Compared letter by letter, so a name said in another script is not checked.
    /// </summary>
    private static (string Said, List<CatalogEntry> Entries)? SharedNameEntries(List<CatalogEntry> catalog, AiOrderItemDraft item, string? message,
        IReadOnlyDictionary<string, int> aliases)
    {
        var said = item.ProductName.Trim();
        if (FindCatalogEntry(catalog, said) is { } picked)
        {
            if (message is null) return null;
            var nameWords = ProductVariants.NameWords(picked.Product);
            var words = ProductVariants.WordsOf(message);
            var joined = string.Concat(words);
            // "A 15" and "A-15" say "A15".
            bool IsSaid(string w) => words.Contains(w) || w.Length > 1 && w.Any(char.IsDigit) && joined.Contains(w, StringComparison.Ordinal);
            var kept = nameWords.Where(IsSaid).ToList();
            if (kept.Count == 0 || kept.Count == nameWords.Count) return null;
            // "2 neeli shirt" read as Blue Shirt: another word stands before the shared one, so the missing word was said in other words.
            // A missing model number ("A15") has no other words.
            var first = words.FindIndex(kept.Contains);
            if (!nameWords.Except(kept).Any(w => w.Any(char.IsDigit)) && first > 0 && !words[first - 1].All(char.IsDigit)) return null;
            said = string.Join(' ', kept);
        }
        if (aliases.ContainsKey(NormalizeAlias(said)) || FindCatalogEntry(catalog, said) is { } exact && !ProductVariants.NamesVariant(exact.Product, said)) return null;
        var wanted = ProductVariants.WordsOf(said);
        if (wanted.Count == 0) return null;
        var entries = catalog.Where(c => wanted.All(ProductVariants.NameWords(c.Product).Contains)).ToList();
        return entries.Count > 1 ? (said, entries) : null;
    }

    /// <summary>The variant choices of a draft line, in catalog order, so the numbers the seller sees are the numbers answered.</summary>
    private static List<CatalogEntry> VariantChoicesOf(List<CatalogEntry> catalog, PendingOrderItemData line) =>
        catalog.Where(c => line.VariantProductIds?.Contains(c.Product.Id) == true).ToList();

    /// <summary>
    /// Sets each catalog line's price from the buyer's price group (Product.PriceA/B/C) once the buyer is known. A wholesale tier, a line the seller
    /// already answered and a line with no catalog product keep their price. A price the seller typed is compared with the buyer's price.
    /// </summary>
    private async Task ApplyBuyerPriceGroupAsync(Seller seller, PendingOrderData pending, CancellationToken ct)
    {
        var lines = pending.Items.Where(i => i.ProductId is not null && !i.IsTierPrice && !i.PriceDecided).ToList();
        if (lines.Count == 0) return;

        var buyer = pending.CustomerName?.Trim().ToLower();
        var group = string.IsNullOrEmpty(buyer) ? null
            : (await _db.Customers.FirstOrDefaultAsync(c => c.SellerId == seller.Id && c.Name.ToLower() == buyer, ct))?.PriceGroup;
        var ids = lines.Select(l => l.ProductId!.Value).ToList();
        var products = await _db.Products.Where(p => p.SellerId == seller.Id && ids.Contains(p.Id)).ToListAsync(ct);

        foreach (var line in lines)
        {
            if (products.FirstOrDefault(p => p.Id == line.ProductId) is not { } product) continue;
            var reference = product.PriceFor(group);
            line.UnitPrice = reference;
            line.StatedPrice = line.WrittenPrice is { } written && written != reference ? written : null;
        }
    }

    /// <summary>Resolves price: the matching wholesale tier for the quantity, else the listing price.</summary>
    private static void ApplyCatalogEntry(PendingOrderItemData line, CatalogEntry entry)
    {
        line.ProductId = entry.Product.Id;
        line.ProductName = ProductVariants.SnapshotName(entry.Product);
        line.VariantProductIds = null;
        line.UnitType = entry.Product.UnitType;
        line.UnitQty = entry.Product.UnitQty;
        var tier = entry.Tiers.Where(t => t.MinQty <= line.Quantity).MaxBy(t => t.MinQty) ?? entry.Tiers.FirstOrDefault();
        line.IsTierPrice = tier is not null;
        line.TierMinQty = tier?.MinQty;
        line.UnitPrice = tier?.PricePerUnit ?? entry.Product.Price;
        // Whole packs of a product that comes in a carton / box: the quantity is packs x pieces, and the pack's price (the one said in this order,
        // else the listed one) is the rate per piece. It is kept like a wholesale tier, so a buyer price group does not replace it.
        if (line.PackCount is { } packs && ProductPack.Of(entry.Product) is { } pack)
        {
            line.Quantity = packs * pack.Qty;
            line.PackName = pack.Name;
            if ((line.PackStatedPrice ?? pack.Price) is { } packPrice)
            {
                line.IsTierPrice = true;
                line.TierMinQty = pack.Qty;
                line.UnitPrice = Math.Round(packPrice / pack.Qty, 2, MidpointRounding.AwayFromZero);
            }
        }
    }

    /// <summary>
    /// Re-entrant: called after building a fresh draft, and again after each missing piece
    /// (a field, an unresolved product, a grouping choice) is filled in. Walks the remaining
    /// gaps in priority order until the draft is ready to save or confirm.
    /// </summary>
    private async Task ContinueResolvingDraftAsync(Seller seller, ConversationSession session, SessionContextData ctx, CancellationToken ct)
    {
        var pending = ctx.PendingOrder!;
        // "Sara 03001234567" with nothing ordered yet: her items are asked first ("order for Sara"), so the next message is read as items and never as the address.
        if (pending.Items.Count == 0 && !string.IsNullOrWhiteSpace(pending.CustomerName) && !pending.FromScreenshot && ctx.QueuedOrders is not { Count: > 0 })
        {
            ctx.OrderForCustomer = new OrderForCustomerData { Name = pending.CustomerName, Phone = pending.Phone, Address = pending.Address, At = DateTime.UtcNow };
            ctx.PendingOrder = null;
            ctx.PendingMissingField = null;
            SetState(session, ConversationState.Idle);
            var shop = Industry(seller);
            var askItems = MessageTemplates.Get("walk-in.items", pending.CustomerName, shop.MainName, shop.SimpleProductName, shop.MainLine);
            if (!(_features.SuggestionButtons && await SendProductPickerAsync(seller, ctx, askItems, ct))) await ReplyAsync(seller, askItems, ct);
            return;
        }
        await ApplyBuyerPriceGroupAsync(seller, pending, ct);

        if (pending.Items.FirstOrDefault(i => i.VariantProductIds is { Count: > 0 }) is { } shared)
        {
            var choices = VariantChoicesOf(await LoadCatalogAsync(seller, ct), shared);
            if (choices.Count == 0)
            {
                // The listings were removed meanwhile: nothing to choose, the line falls through to the product question.
                shared.VariantProductIds = null;
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;
            }
            ctx.PendingMissingField = "VariantChoice";
            SetState(session, ConversationState.AwaitingOrderMissingFields);
            await SendChoicesAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("variants.002", shared.ProductName),
                choices.Select((c, i) => new ChoiceOption(c.Label, (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList(), ct);
            return;
        }

        var unresolved = pending.Items.FirstOrDefault(i => i.UnitPrice < 0);
        if (unresolved is not null)
        {
            // "2 shirt 1500" with the price written and no near-miss question: the product is added with that price, no catalog setup loop.
            if (unresolved.WrittenPrice is { } quickPrice && quickPrice > 0 && unresolved.MeantProducts is not { Count: > 0 })
            {
                var quick = new Product { SellerId = seller.Id, Name = unresolved.ProductName, Price = quickPrice };
                _db.Products.Add(quick);
                await _db.SaveChangesAsync(ct);
                ApplyResolvedProductToPendingItem(pending, unresolved.ProductName, new CatalogEntry(quick, quick.Name, Array.Empty<PriceTier>()));
                await ReplyAsync(seller, MessageTemplates.Get("order-flow.021", quick.Name, Formatters.Money(quickPrice)), ct);
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;
            }
            ctx.PendingNewProductName = unresolved.ProductName;
            ctx.PendingMissingField = "ProductChoice";
            SetState(session, ConversationState.AwaitingOrderMissingFields);
            // A near miss of a catalog name is most likely a typo: offer the nearest products as taps (or name the closest one in the typed hint).
            var catalog = await LoadCatalogAsync(seller, ct);
            // The products the model thought were meant, but was not sure of, come first.
            var meant = unresolved.MeantProducts is { Count: > 0 };
            IReadOnlyList<string> nearest = meant ? unresolved.MeantProducts! : TextDistance.Nearest(unresolved.ProductName, catalog.Select(c => c.Label), 2, 3);
            // No near miss: products sharing a word with the name are offered ("Ayesha 2 suit" -> the catalog's "Lawn Suit").
            if (nearest.Count == 0) nearest = WordSharingLabels(unresolved.ProductName, catalog);
            var suggestions = _features.SuggestionButtons ? BuildSuggestions(catalog, nearest) : new List<ProductSuggestion>();
            ctx.ProductSuggestions = suggestions.Count > 0 ? suggestions : null;
            var intro = MessageTemplates.Get(meant ? "model-first.match.ask" : "order-flow.049", unresolved.ProductName);
            if (suggestions.Count > 0)
            {
                // The buttons cut long names: the full names and prices are written out here.
                var listed = suggestions.Select(sg => $"• {sg.Label} - {Formatters.Money(catalog.FirstOrDefault(c => c.Label == sg.Label)?.Product.Price ?? 0)}");
                intro += "\n\n" + MessageTemplates.Get("order-flow.suggest.list", string.Join("\n", listed));
                var titles = suggestions.Select(s => s.Title).ToList();
                if (titles.Count < 3) titles.Add(NewProductButtonTitle);
                await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("order-flow.004", intro), titles, ct);
                return;
            }
            var guess = nearest.Count > 0 ? nearest[0] : null;
            var prompt = intro + (guess is null ? "" : MessageTemplates.Get("order-flow.guess.001", guess));
            if (meant)
            {
                await ReplyAsync(seller, prompt, ct);
                return;
            }
            // The text points at taps below: they must be sent. The picker's row "1" is the new product; typed names still search.
            await SendExistingProductPickerAsync(seller, ctx, unresolved.ProductName, prompt, ct);
            // Same answers as the text question: row "1" or a tapped product row (handled by the ProductChoice step).
            ctx.PendingMissingField = "ProductChoice";
            return;
        }

        if (pending.Items.FirstOrDefault(i => i.StatedPrice is not null) is { } priced)
        {
            // The seller has given the same price answer every time so far (ConversationEngine.Strategy.cs): applied without the question. The draft still shows the price before YES.
            if (await UsualPriceAnswerAsync(seller, ct) is { } usual)
            {
                await ApplyPriceAnswerAsync(seller, priced, usual, ct);
                priced.AutoPriceArm = PriceArm(usual);
                await RecordPriceDecisionAsync(seller, usual, ct);
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;
            }
            ctx.PendingMissingField = "PriceChoice";
            SetState(session, ConversationState.AwaitingOrderMissingFields);
            await SendChoicesAsync(seller.WhatsAppPhoneNumber,
                MessageTemplates.Get("order-flow.005", priced.ProductName, Formatters.Money(priced.UnitPrice), Formatters.Money(priced.StatedPrice!.Value)),
                new List<ChoiceOption>
                {
                    new($"{Formatters.Money(priced.StatedPrice.Value)} par bechein", "1"),
                    new($"Catalog rate {Formatters.Money(priced.UnitPrice)}", "2"),
                    new("Catalog update karein", "3")
                }, ct);
            return;
        }

        // A delivery charge written in the message is applied as before, unless the seller has often changed it (ConversationEngine.Strategy.cs): then they are asked.
        if (pending.TextDeliveryCharge is { } writtenDelivery && !pending.DeliveryDecided)
        {
            if (await DeliveryAskNeededAsync(seller, ct))
            {
                ctx.PendingMissingField = "DeliveryChoice";
                SetState(session, ConversationState.AwaitingOrderMissingFields);
                await SendChoicesAsync(seller.WhatsAppPhoneNumber,
                    MessageTemplates.Get("order-flow.059", Formatters.Money(writtenDelivery), Formatters.Money(seller.DefaultDeliveryCharge)),
                    new List<ChoiceOption>
                    {
                        new($"Delivery {Formatters.Money(writtenDelivery)}", "1"),
                        new($"Default {Formatters.Money(seller.DefaultDeliveryCharge)}", "2")
                    }, ct);
                return;
            }
            pending.DeliveryDecided = true;
            await RecordDeliveryDecisionAsync(seller, keptWritten: true, ct);
        }

        // No name and no phone: the customer is optional. The order is saved under the shared "Walk-in" customer instead of stopping to ask.
        if (string.IsNullOrWhiteSpace(pending.CustomerName) && string.IsNullOrWhiteSpace(pending.Phone) && !pending.FromScreenshot)
        {
            pending.CustomerName = WalkInCustomer;
            pending.PhoneLater = true;
        }

        if (string.IsNullOrWhiteSpace(pending.CustomerName))
        {
            ctx.PendingMissingField = "CustomerName";
            SetState(session, ConversationState.AwaitingOrderMissingFields);
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.006"), ct);
            return;
        }

        // No phone in the message, but the seller already has exactly one customer with this exact name: that customer's phone is used (seen live: "Sara Ali ko 2 Frock"
        // asked for her number again). Two customers with the same name are not guessed: the phone is still asked.
        if (string.IsNullOrWhiteSpace(pending.Phone) && !pending.PaidInFull && !string.IsNullOrWhiteSpace(pending.CustomerName))
        {
            var savedPhones = await _db.Customers.AsNoTracking()
                .Where(c => c.SellerId == seller.Id && c.DeletedAt == null && c.Name.ToLower() == pending.CustomerName.Trim().ToLower() && c.Phone != null)
                .Select(c => c.Phone).Take(2).ToListAsync(ct);
            if (savedPhones.Count == 1 && savedPhones[0] is { } savedPhone && IsPlausiblePhone(savedPhone)) pending.Phone = savedPhone;
        }

        // A phone read from the message ("030011122": a digit short) is checked like one typed as an answer, instead of being saved as it is.
        string? badPhone = null;
        if (!pending.PaidInFull && !string.IsNullOrWhiteSpace(pending.Phone) && !IsPlausiblePhone(pending.Phone))
        {
            badPhone = pending.Phone.Trim();
            pending.Phone = null;
        }

        // A shop that sells only at the counter is not asked for a phone on every order.
        if (string.IsNullOrWhiteSpace(pending.Phone) && !pending.PaidInFull && !pending.PhoneLater && seller.SalesMode != "counter")
        {
            ctx.PendingMissingField = "Phone";
            SetState(session, ConversationState.AwaitingOrderMissingFields);
            var waiting = ctx.QueuedOrders?.Count ?? 0;
            await ReplyAsync(seller, badPhone is null
                ? (waiting > 0 && !string.IsNullOrWhiteSpace(pending.CustomerName)
                    ? MessageTemplates.Get("order-flow.phonemany", pending.CustomerName, waiting)
                    : MessageTemplates.Get("order-flow.034"))
                : MessageTemplates.Get("order-flow.035", badPhone, badPhone.Count(char.IsDigit)), ct);
            return;
        }

        // A delivery shop needs somewhere to send the parcel: the address is asked once, after the phone, and "skip" moves on without it.
        if ((seller.SalesMode == "delivery" || DeliversByDefault(seller)) && string.IsNullOrWhiteSpace(pending.Address) && !pending.AddressAsked && !pending.PaidInFull)
        {
            pending.AddressAsked = true;
            ctx.PendingMissingField = "Address";
            SetState(session, ConversationState.AwaitingOrderMissingFields);
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.address.ask", pending.CustomerName ?? ""), ct);
            return;
        }

        // "Ali" with the phone of the saved "Muhammad Ali": ask before a second, split customer record is created.
        if (!pending.PaidInFull && !pending.CustomerMatchResolved && await FindRelatedCustomerByPhoneAsync(seller, pending, ct) is { } related)
        {
            ctx.PendingMissingField = "CustomerMatch";
            ctx.PendingCustomerMatchName = related.Name;
            SetState(session, ConversationState.AwaitingOrderMissingFields);
            await ReplyAsync(seller,
                MessageTemplates.Get("order-flow.007", related.Name, pending.CustomerName, related.Name, pending.CustomerName), ct);
            return;
        }

        MergeSameProductLines(pending);
        await ApplyDiscountAsync(seller, pending, ct);

        var duplicate = pending.PaidInFull || pending.DuplicateAccepted || pending.CustomerName == WalkInCustomer ? null : await FindPossibleDuplicateAsync(seller, pending, ct); // two counter buyers may buy the same thing
        if (duplicate is not null)
        {
            pending.DuplicateOfOrderId = duplicate.Id;
            SetState(session, ConversationState.AwaitingDuplicateOrderConfirmation);
            var minutes = Math.Max(1, (int)(DateTime.UtcNow - duplicate.CreatedAt).TotalMinutes);
            await AskDuplicateAsync(seller, MessageTemplates.Get("order-flow.008", pending.CustomerName, minutes, duplicate.Id), ct);
            return;
        }

        SetState(session, ConversationState.AwaitingOrderConfirmation);
        await SendDraftConfirmationAsync(seller, await ConfirmationTextAsync(seller, pending, ct), ct);
    }

    /// <summary>
    /// Two plain lines that ended on the same catalog product at the same price ("2 Silk Siut aur 1 Silk Suit" after the typo was fixed) become one line
    /// with the summed quantity. Lines with a tier, pack or stated price are left alone: their price depends on the quantity.
    /// </summary>
    private static void MergeSameProductLines(PendingOrderData pending)
    {
        static bool Plain(PendingOrderItemData i) => i.ProductId is not null && i.UnitPrice >= 0 && !i.IsTierPrice && i.PackCount is null
            && i.StatedPrice is null && i.PackStatedPrice is null && i.VariantProductIds is null;

        var merged = new List<PendingOrderItemData>();
        foreach (var item in pending.Items)
        {
            var same = Plain(item) ? merged.FirstOrDefault(m => Plain(m) && m.ProductId == item.ProductId && m.UnitPrice == item.UnitPrice
                && m.UnitType == item.UnitType && m.UnitQty == item.UnitQty) : null;
            if (same is null) merged.Add(item);
            else same.Quantity += item.Quantity;
        }
        if (merged.Count != pending.Items.Count) pending.Items = merged;
    }

    private async Task ApplyDiscountAsync(Seller seller, PendingOrderData pending, CancellationToken ct)
    {
        pending.Subtotal = pending.Items.Where(i => i.UnitPrice >= 0).Sum(i => i.UnitPrice * i.Quantity);
        pending.DiscountAmount = 0;
        // Features:Discounts off: no code, category sale or hand-given discount is applied, whatever was saved before it was switched off.
        if (!_features.Discounts)
        {
            pending.DiscountCode = null;
            pending.DeliveryCharge ??= seller.DefaultDeliveryCharge;
            pending.Total = OrderTotal(pending.Subtotal, 0, pending.DeliveryCharge.Value);
            return;
        }

        var lines = pending.Items.Where(i => i.UnitPrice >= 0).Select(i => (ProductId: (int?)i.ProductId, Amount: i.UnitPrice * i.Quantity)).ToList();
        Discount? discount = null;
        if (!string.IsNullOrWhiteSpace(pending.DiscountCode))
        {
            var code = pending.DiscountCode.ToUpperInvariant();
            var now = DateTime.UtcNow;
            discount = await _db.Discounts.FirstOrDefaultAsync(d =>
                d.SellerId == seller.Id && d.IsActive && d.Code == code && (d.ExpiresAt == null || d.ExpiresAt > now), ct);
        }

        if (discount is null)
        {
            // No (valid) code typed: a running category sale that matches these items applies by itself.
            (discount, pending.DiscountAmount) = await BestCategorySaleAsync(seller, lines, ct);
            if (discount is not null) pending.DiscountCode = discount.Code;
        }
        else if (discount.Category is not null)
        {
            var categories = await ProductCategoriesAsync(seller, lines.Select(l => l.ProductId), ct);
            pending.DiscountAmount = Math.Round(CategoryBase(lines, categories, discount.Category) * discount.Value / 100m, 2);
        }
        else
        {
            pending.DiscountAmount = discount.Type == DiscountType.Percent
                ? Math.Round(pending.Subtotal * discount.Value / 100m, 2)
                : discount.Value;
        }

        pending.DeliveryCharge ??= seller.DefaultDeliveryCharge;
        pending.Total = OrderTotal(pending.Subtotal, pending.DiscountAmount, pending.DeliveryCharge.Value);
    }

    /// <summary>Discounts apply to the goods only; delivery is added on top.</summary>
    private static decimal OrderTotal(decimal subtotal, decimal discount, decimal delivery) => Math.Max(0, subtotal - discount) + delivery;

    private Task<Order?> FindPossibleDuplicateAsync(Seller seller, PendingOrderData pending, CancellationToken ct)
    {
        var window = DateTime.UtcNow.AddMinutes(-30);
        var firstItemName = pending.Items.FirstOrDefault()?.ProductName;
        return _db.Orders.Include(o => o.Customer).Include(o => o.Items)
            .Where(o => o.SellerId == seller.Id
                && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned
                && o.CreatedAt >= window
                && o.Customer!.Name.ToLower() == pending.CustomerName!.ToLower()
                && o.Items.Any(i => i.ProductNameSnapshot == firstItemName))
            .OrderByDescending(o => o.CreatedAt)
            .FirstOrDefaultAsync(ct)!;
    }

    private static OrderPaymentMethod ResolvePaymentMethod(string? text)
    {
        var t = (text ?? "").ToLowerInvariant();
        if (t.Contains("safepay") || t.Contains("card") || t.Contains("gateway")) return OrderPaymentMethod.Gateway;
        if (t.Contains("jazz") || t.Contains("easy") || t.Contains("bank") || t.Contains("advance") || t.Contains("prepaid")) return OrderPaymentMethod.Manual;
        return OrderPaymentMethod.Cod; // COD is the default payment method (spec V1)
    }

    private static string PaymentLabel(OrderPaymentMethod method, string? text) => method switch
    {
        OrderPaymentMethod.Cod => MessageTemplates.Get("order-flow.040"),
        OrderPaymentMethod.Gateway => MessageTemplates.Get("order-flow.041"),
        _ => string.IsNullOrWhiteSpace(text) ? "Advance (JazzCash/Easypaisa/Bank)" : text!
    };

    /// <summary>The "Confirm order" text plus the catalog products' custom values (seller-facing, so private fields included).</summary>
    private async Task<string> ConfirmationTextAsync(Seller seller, PendingOrderData pending, CancellationToken ct)
    {
        var ids = pending.Items.Where(i => i.ProductId != null).Select(i => i.ProductId!.Value).Distinct().ToList();
        var fields = await ProductFieldTextAsync(seller, ids, publicOnly: false, ct);
        var extras = pending.Items.Where(i => i.ProductId is { } id && fields.ContainsKey(id))
            .Select(i => $"🏷️ {i.ProductName}: {string.Join(" · ", fields[i.ProductId!.Value])}").Distinct().ToList();
        return BuildConfirmationText(seller.PreferredLanguage, pending, extras);
    }

    private static string BuildConfirmationText(string language, PendingOrderData pending, IReadOnlyList<string>? extras = null)
    {
        var lang = Lang.Normalize(language);
        if (lang == Lang.UrduScript)
        {
            var urdu = new List<string>
            {
                MessageTemplates.Get("order-flow.053"),
                $"گاہک: {pending.CustomerName}",
                "پروڈکٹ: " + string.Join("، ", pending.Items.Select(i => $"{i.ProductName} — {i.Quantity} عدد")),
                $"قیمت: {pending.Total:#,0} روپے"
            };
            if (pending.AdvancePaid is > 0) urdu.Add($"ایڈوانس: {pending.AdvancePaid:#,0} روپے");
            if (pending.DeliveryCharge is > 0) urdu.Add($"(ڈیلیوری {pending.DeliveryCharge:#,0} روپے شامل — بدلنے کے لیے لکھیں: delivery 300)");
            if (!string.IsNullOrWhiteSpace(pending.Phone)) urdu.Add($"فون: {pending.Phone}");
            if (!string.IsNullOrWhiteSpace(pending.Address)) urdu.Add($"پتہ: {pending.Address}");
            if (extras is { Count: > 0 }) urdu.AddRange(extras);
            // This card is already in Urdu script, so the translating sender leaves it alone: its notes are translated here.
            if (ReviewNoteLines(pending) is { Count: > 0 } notes) urdu.Add(MessageTranslations.TranslateKnownParts(string.Join("\n", notes), lang, out _));
            urdu.Add("");
            urdu.Add("تصدیق کے لیے \"ہاں\" لکھیں");
            return string.Join("\n", urdu);
        }

        // Verified in two seconds: who, what, money. One emoji anchor per line; the amount line carries paid and balance together.
        var lines = new List<string>
        {
            pending.FromScreenshot ? MessageTemplates.Get("order-flow.054") : MessageTemplates.Get("order-flow.055"),
            "👤 Customer: " + pending.CustomerName + (string.IsNullOrWhiteSpace(pending.Phone) ? "" : $" ({pending.Phone})")
        };
        lines.AddRange(ItemCardLines(pending));
        lines.Add(TotalCardLine(pending));
        if (ChangeDue(pending) is > 0 and var change) lines.Add(MessageTemplates.Get("order-card.change", Formatters.Money(change)));
        lines.Add(MessageTemplates.Get("order-card.payment", PaymentCardText(pending)));
        if (!string.IsNullOrWhiteSpace(pending.Address)) lines.Add($"📍 Address: {pending.Address}");
        if (pending.CommentLeadNumber is { } leadNumber) lines.Add($"🔗 Source: Instagram comment lead #{leadNumber}");
        else if (!string.IsNullOrWhiteSpace(pending.OrderSource)) lines.Add($"🔗 Source: {Formatters.SourceLabel(pending.OrderSource)}");
        if (pending.DiscountAmount > 0) lines.Add($"🏷️ Discount ({pending.DiscountCode?.ToUpperInvariant()}): -{Formatters.Money(pending.DiscountAmount)}");
        if (pending.DeliveryCharge is > 0) lines.Add(MessageTemplates.Get("order-card.delivery", Formatters.Money(pending.DeliveryCharge.Value)));
        if (extras is { Count: > 0 }) lines.AddRange(extras);
        lines.AddRange(ReviewNoteLines(pending));
        lines.Add("");
        lines.Add(ConfirmTypedHint);
        return string.Join("\n", lines);
    }

    /// <summary>
    /// What the reader assumed, ignored and skipped, in plain words on the confirmation card. A section appears only when it has something to say,
    /// so a fully specified order keeps the clean card.
    /// </summary>
    internal static List<string> ReviewNoteLines(PendingOrderData pending)
    {
        var assumed = pending.Assumed.ToList();
        if (!pending.PaidInFull && string.IsNullOrWhiteSpace(pending.PaymentMethodText)) assumed.Add(MessageTemplates.Get("order-notes.payment"));
        var skipped = new List<string>();
        if (!pending.PaidInFull && string.IsNullOrWhiteSpace(pending.Address)) skipped.Add(MessageTemplates.Get("order-notes.address"));
        if (pending.PhoneLater && string.IsNullOrWhiteSpace(pending.Phone)) skipped.Add(MessageTemplates.Get("order-notes.phone"));

        var lines = new List<string>();
        void Section(string headerKey, IReadOnlyList<string> notes)
        {
            if (notes.Count == 0) return;
            lines.Add(MessageTemplates.Get(headerKey));
            lines.AddRange(notes.Select(n => "• " + n));
        }
        Section("order-notes.assumed", assumed);
        Section("order-notes.ignored", pending.Ignored);
        Section("order-notes.skipped", skipped);
        return lines;
    }

    /// <summary>"📦 Item: 2 × Shirt" for one product, a short list for several, and the pack or tier rate when the seller bought by pack.</summary>
    private static List<string> ItemCardLines(PendingOrderData pending)
    {
        if (pending.Items.Count != 1) return new List<string> { "📦 Items:" }.Concat(pending.Items.Select(i => $"   {i.Quantity} × {Formatters.Isolate(i.ProductName)}")).ToList();

        var item = pending.Items[0];
        if (item is { PackCount: { } packCount, PackName: { } packName })
            return new List<string> { $"📦 Item: {item.ProductName} · {packCount} {packName} ({Formatters.Quantity(item.Quantity)}{Formatters.UnitShort(item.UnitType)}) · {Formatters.Money(item.UnitPrice * item.Quantity / packCount)}/{packName}" };
        if (item.IsTierPrice)
            return new List<string> { $"📦 Item: {Formatters.Quantity(item.Quantity)}{Formatters.UnitShort(item.UnitType)} {item.ProductName} · {Formatters.Money(item.UnitPrice)}/{Formatters.UnitShort(item.UnitType).Trim()} ({Formatters.Quantity(item.TierMinQty ?? 1)}{Formatters.UnitShort(item.UnitType)}+ tier)" };
        if (IsPack(item))
            return new List<string> { $"📦 Item: {item.ProductName} ({Formatters.Quantity(item.UnitQty)}{Formatters.UnitShort(item.UnitType)} pack) × {item.Quantity} = {Formatters.Quantity(item.UnitQty * item.Quantity)}{Formatters.UnitShort(item.UnitType)}" };
        return new List<string> { $"📦 Item: {item.Quantity} × {Formatters.Isolate(item.ProductName)}" };
    }

    /// <summary>"💰 Total: Rs.1,500 | Paid: Rs.500 | Baqi: Rs.1,000". Paid is the whole total for a counter sale or a full advance.</summary>
    private static string TotalCardLine(PendingOrderData pending)
    {
        var paid = pending.PaidInFull ? pending.Total : Math.Min(pending.Total, pending.AdvancePaid ?? 0);
        var balance = Math.Max(0, pending.Total - paid);
        return MessageTemplates.Get("order-card.total", Formatters.Money(pending.Total), Formatters.Money(paid), Formatters.Money(balance));
    }

    /// <summary>Advance above the order total: cash the seller hands back or credits. The stored order keeps Paid = Total.</summary>
    private static decimal ChangeDue(PendingOrderData pending) =>
        pending.PaidInFull ? 0 : Math.Max(0, (pending.AdvancePaid ?? 0) - pending.Total);

    private static string PaymentCardText(PendingOrderData pending)
    {
        var label = pending.PaidInFull
            ? (ResolvePaymentMethod(pending.PaymentMethodText) == OrderPaymentMethod.Cod ? "Cash" : pending.PaymentMethodText) + " (counter sale)"
            : PaymentLabel(ResolvePaymentMethod(pending.PaymentMethodText), pending.PaymentMethodText);
        return pending.PaidInFull && pending.SoldAt is { } soldAt ? $"{label} ({soldAt:dd MMM} ki sale)" : label;
    }

    // Labels double as the typed commands they stand for (a tap arrives as its label; the translating sender maps translated labels back).
    internal static readonly string[] ConfirmButtonLabels = { "✅ Save", "✏️ Edit", "❌ Cancel" };
    private static readonly string[] ConfirmButtonCommands = { "yes", "edit", "cancel" };
    private static string ConfirmTypedHint => MessageTemplates.Get("order-flow.050");
    private const int MaxButtonBodyLength = 1000;

    /// <summary>The order draft with Save / Edit / Cancel taps; plain text with the typed hint when buttons are off or the draft is too long for a button message.</summary>
    private async Task SendDraftConfirmationAsync(Seller seller, string text, CancellationToken ct)
    {
        var body = text.EndsWith(ConfirmTypedHint, StringComparison.Ordinal) ? MessageTemplates.Get("order-flow.051", text[..^ConfirmTypedHint.Length]) : text;
        if (!_features.ConfirmButtons || body.Length > MaxButtonBodyLength)
        {
            await ReplyAsync(seller, text, ct);
            return;
        }
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, body, ConfirmButtonLabels, ct);
    }

    private static bool IsPack(PendingOrderItemData item) => item.UnitType != "piece" || item.UnitQty != 1;

    // Escape phrases that clear an order draft only when they OPEN the message ("khatam karo", "chhoro yaar", "shuru se karenge").
    // A phrase followed by a negation ("cancel mat karna", "cancel nahi") is not an escape, and a phrase mid-sentence never is.
    private static readonly string[] LeavePhrases =
    {
        "cancel", "back", "chhoro", "chhodo", "chhod do", "chhor do", "rehne do", "khatam karo", "khatam kar do", "shuru se"
    };

    private static readonly string[] NegationWords = { "mat", "nahi", "nahin", "not", "no", "na" };

    private static bool OpensWithLeavePhrase(string text)
    {
        foreach (var phrase in LeavePhrases)
        {
            if (text.Equals(phrase, StringComparison.OrdinalIgnoreCase)) return true;
            if (!text.StartsWith(phrase + " ", StringComparison.OrdinalIgnoreCase)) continue;
            var rest = text[(phrase.Length + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // "Cancel Fashion Boutique": capitalised words after the phrase are a name, not a command.
            if (rest.Any(w => char.IsUpper(w[0]))) return false;
            return !NegationWords.Contains(rest.FirstOrDefault() ?? "", StringComparer.OrdinalIgnoreCase);
        }
        return false;
    }

    // "Nahi bhai, cancel karo": a refusal followed by an instruction to cancel is a cancel. "cancel mat karna" (a negation after the phrase) is not.
    private static readonly Regex NegatedCancelInstruction = new(
        @"^(?:nahi|nahin|no)[\s,.!]*(?:bhai|yar|ji|sir|please|bas)?[\s,.!]*(?:cancel|chhoro|chhodo)\s+(?:karo|kar\s*do|kardo|kar\s+dein|karein|krdo|kr\s+do|kr\s+dein)[.!]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex StopPhrase = new(@"^(?:band|rok|mat)\s+(?:karo|kro|do|kar\s*do)\b|^(?:بند|روک)\s+(?:کرو|دو)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly HashSet<string> CancelWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "cancel", "stop", "back", "no", "nahi", "nahin", "chhod do", "chhodo", "chhoro", "chhor do", "rehne do", "رہنے دو", "نہیں"
    };

    /// <summary>Catalog labels that share a word (3+ letters) with a product name the seller typed.</summary>
    private static IReadOnlyList<string> WordSharingLabels(string name, IReadOnlyList<CatalogEntry> catalog)
    {
        var words = NameWords(name);
        if (words.Count == 0) return Array.Empty<string>();
        return catalog.Where(c => NameWords(c.Label).Overlaps(words)).Select(c => c.Label).Take(3).ToList();
    }

    private static HashSet<string> NameWords(string text) =>
        Regex.Split(text.ToLowerInvariant(), @"[^\p{L}]+").Where(w => w.Length >= 3).ToHashSet();

    // While an order is half-entered, a cancel word or any command (menu, help, catalog, ...) abandons the draft
    // instead of being swallowed as a customer name or phone number. Product-add lines keep the draft.
    private async Task<bool> TryLeaveOrderDraftAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var trimmed = message.Trim();
        // "cancel 1 cancel 2 cancel 3" is order cancels, not an answer to the draft: keep the draft and say what to type.
        if (CommandParser.IsNumberedCancelRun(trimmed))
        {
            await ReplyAsync(seller, MessageTemplates.Get("notice.draft.001"), ct);
            return true;
        }
        // A name or phone is asked and the seller said "no" / "rehne do" / "chhod do": that may mean "skip", so ask and keep the draft (as for a voice note).
        if (session.State == ConversationState.AwaitingOrderMissingFields && ctx.PendingMissingField is "Phone" or "CustomerName" && IsAmbiguousLeave(trimmed))
        {
            await ReplyAsync(seller, MessageTemplates.Get("voice-confirm.fieldentry"), ct);
            return true;
        }
        // "delivery 300" while confirming changes this order's delivery, not the seller default.
        if (session.State == ConversationState.AwaitingOrderConfirmation
            && (CommandParser.TryParseDeliveryAmount(trimmed, out _) || trimmed.Length <= 30 && CommandParser.TryFindAdvanceInOrderText(trimmed, out _))) return false;
        var command = CommandParser.TryParse(trimmed);
        var isCancel = CancelWords.Contains(trimmed);
        // A loose rule's guess ("back pack 2 aur dal do" read as a report) never leaves the draft.
        var isCommand = command is not null && IsExactCommand(trimmed)
            && command.Kind is not (CommandKind.AddProduct or CommandKind.AddProductsBulk or CommandKind.MoreCustomers);
        // A longer sentence that opens with a leave phrase may be about the order ("back side pe naam likhna"): ask before dropping it.
        if (!isCancel && !isCommand && (OpensWithLeavePhrase(trimmed) || NegatedCancelInstruction.IsMatch(trimmed)))
        {
            if (HasUnsavedWork(session.State, ctx))
            {
                await AskBeforeDiscardAsync(seller, session.State, ctx, ct);
                return true;
            }
            isCancel = true;
        }
        if (!isCancel && !isCommand) return false;

        // "edit order 1" for an order that does not exist: say so and keep the draft, instead of throwing it away.
        if (!isCancel && command!.Kind == CommandKind.EditOrder && command.Number is { } missingNo
            && !await _db.Orders.AnyAsync(o => o.SellerId == seller.Id && o.Id == missingNo, ct))
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.028", missingNo), ct);
            return true;
        }

        // A command is not a cancel: an unsaved draft is never dropped by it. The command runs, then the draft comes back with its question.
        if (!isCancel && HasUnsavedWork(session.State, ctx))
        {
            var held = PauseDraft(session, ctx);
            ResetFlowContext(ctx);
            SetState(session, ConversationState.Idle);
            await ExecuteCommandAsync(seller, session, ctx, command!, ct);
            await ResumeDraftIfNothingStartedAsync(seller, session, ctx, held, ct);
            return true;
        }

        if (isCancel) await RetractAutoPricesAsync(seller, ctx.PendingOrder, ct);
        ResetFlowContext(ctx);
        SetState(session, ConversationState.Idle);

        if (isCancel)
        {
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.009"), ct);
            return true;
        }

        await ReplyAsync(seller, MessageTemplates.Get("order-flow.010"), ct);
        await ExecuteCommandAsync(seller, session, ctx, command!, ct);
        return true;
    }

    internal const string ShortStockSaveTap = "Phir bhi save";
    internal const string DraftEditRowPrefix = "draft-edit:";

    /// <summary>"Edit" on the draft: what to change as a tap list. Each row asks for one new value, so the seller never has to know the typed syntax.</summary>
    private async Task SendDraftEditMenuAsync(Seller seller, PendingOrderData draft, CancellationToken ct)
    {
        var rows = new List<MenuRow>
        {
            new(DraftEditRowPrefix + "name", "👤 Customer ka naam"),
            new(DraftEditRowPrefix + "phone", "📞 Phone number"),
            new(DraftEditRowPrefix + "address", "📍 Address"),
            new(DraftEditRowPrefix + "payment", "💳 Payment"),
            new(DraftEditRowPrefix + "qty", "🔢 Quantity"),
            new(DraftEditRowPrefix + "price", "🏷️ Item ki price")
        };
        if (draft.Items.Count > 1) rows.Add(new(DraftEditRowPrefix + "remove", "🗑️ Item hatayein"));
        rows.Add(new(DraftEditRowPrefix + "back", "↩️ Draft par wapas"));
        var body = MessageTemplates.Get("order-flow.edit.010");
        _lastReply = body;
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, body, "Chunein 👇", new[] { new MenuSection("Kya badalna hai?", rows) }, ct);
    }

    private async Task AskDraftEditValueAsync(Seller seller, SessionContextData ctx, PendingOrderData draft, string field, CancellationToken ct)
    {
        ctx.PendingEditField = null;
        string? ask;
        switch (field)
        {
            case "name": ask = MessageTemplates.Get("order-flow.edit.011"); break;
            case "phone": ask = MessageTemplates.Get("order-flow.edit.012"); break;
            case "address": ask = MessageTemplates.Get("order-flow.edit.013"); break;
            case "payment": ask = MessageTemplates.Get("order-flow.edit.014"); break;
            case "qty":
                ask = draft.Items.Count == 1
                    ? MessageTemplates.Get("order-flow.edit.015", MaxEditQuantity)
                    : MessageTemplates.Get("order-flow.edit.016", DraftItemList(draft));
                break;
            case "price":
                ask = draft.Items.Count == 1
                    ? MessageTemplates.Get("order-flow.edit.019")
                    : MessageTemplates.Get("order-flow.edit.020", DraftItemList(draft));
                break;
            case "remove":
                ask = draft.Items.Count > 1 ? MessageTemplates.Get("order-flow.edit.017", DraftItemList(draft)) : MessageTemplates.Get("order-flow.edit.005");
                if (draft.Items.Count <= 1) { await ReplyAsync(seller, ask, ct); return; }
                break;
            default:
                // "back" (or an unknown row): show the draft again, unchanged.
                await SendDraftConfirmationAsync(seller, BuildConfirmationText(seller.PreferredLanguage, draft), ct);
                return;
        }
        ctx.PendingEditField = field;
        await ReplyAsync(seller, ask, ct);
    }

    private static string DraftItemList(PendingOrderData draft) =>
        string.Join("\n", draft.Items.Select((item, i) => $"{i + 1}) {item.ProductName} x{Formatters.Quantity(item.Quantity)}"));

    private static string DraftEditNumberExample(string field, PendingOrderData draft) =>
        field == "qty" ? (draft.Items.Count == 1 ? "3" : "2 3")
        : field == "price" ? (draft.Items.Count == 1 ? "1500" : "2 1500") : "1";

    /// <summary>The seller's plain value for a tapped field, as the typed edit line the existing checks understand; null when it is not usable (a number was expected).</summary>
    private static string? DraftEditValueAsTyped(string field, PendingOrderData draft, string value)
    {
        value = System.Text.RegularExpressions.Regex.Replace(value, @"\s+", " ");
        switch (field)
        {
            case "name":
            case "phone":
            case "address":
            case "payment":
                return $"{field} {value}";
            case "qty":
                if (draft.Items.Count == 1) return int.TryParse(value, out var only) && only >= 0 ? $"item 1 qty {only}" : null;
                return System.Text.RegularExpressions.Regex.Match(value, @"^(?<n>\d{1,3})\D+(?<q>\d{1,4})$") is { Success: true } m ? $"item {m.Groups["n"].Value} qty {m.Groups["q"].Value}" : null;
            case "price":
                if (draft.Items.Count == 1) return System.Text.RegularExpressions.Regex.IsMatch(value, @"^\d{1,8}(?:\.\d{1,2})?$") ? $"item 1 price {value}" : null;
                return System.Text.RegularExpressions.Regex.Match(value, @"^(?<n>\d{1,3})\s+(?<p>\d{1,8}(?:\.\d{1,2})?)$") is { Success: true } pm ? $"item {pm.Groups["n"].Value} price {pm.Groups["p"].Value}" : null;
            case "remove":
                return System.Text.RegularExpressions.Regex.IsMatch(value, @"^\d{1,3}$") ? $"item {value} remove" : null;
            default:
                return null;
        }
    }

    private static readonly string[] DraftPaymentWords = { "cod", "cash", "bank", "jazzcash", "easypaisa", "card", "transfer" };

    private static readonly System.Text.RegularExpressions.Regex DraftItemEdit = new(@"^item\s+(?<n>\d{1,3})\s+(?:qty\s+(?<q>\d{1,4})|(?:price|rate)\s+(?<p>\d{1,8}(?:\.\d{1,2})?)|(?<rm>remove))$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex DraftFieldEdit = new(@"^(?<field>phone|address|name|payment)\s+(?<value>.{2,200})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>A discount typed on the draft is saved under this code, so discount reports show hand-given discounts on their own line.</summary>
    internal const string ManualDiscountCode = "MANUAL";
    private static readonly System.Text.RegularExpressions.Regex ManualDiscount = new(
        @"^(?:discount|disc|chhoot|chhot|chut|riayat|رعایت|ڈسکاؤنٹ)\s*[:=-]?\s*(?:rs\.?\s*)?(?<n>\d{1,7}(?:\.\d+)?)\s*(?<pct>%|percent|feesad|فیصد)?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex LeadingNonLetters = new(@"^[^\p{L}\p{N}]+", System.Text.RegularExpressions.RegexOptions.Compiled);

    private async Task HandleOrderConfirmationAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        // Edit menu: a tapped row asks for that field's new value; the next plain message is the value and goes through the typed-edit checks below.
        if (ctx.PendingOrder is { } menuDraft)
        {
            var tapped = message.Trim();
            if (tapped.StartsWith(DraftEditRowPrefix, StringComparison.Ordinal))
            {
                await AskDraftEditValueAsync(seller, ctx, menuDraft, tapped[DraftEditRowPrefix.Length..], ct);
                return;
            }
            if (ctx.PendingEditField is { } awaitingField)
            {
                ctx.PendingEditField = null;
                if (!CommandParser.IsAffirmative(message) && !CommandParser.IsAcknowledgement(message) && !tapped.Equals("edit", StringComparison.OrdinalIgnoreCase))
                {
                    if (DraftEditValueAsTyped(awaitingField, menuDraft, tapped) is not { } typed)
                    {
                        ctx.PendingEditField = awaitingField;
                        await ReplyAsync(seller, MessageTemplates.Get("order-flow.edit.018", DraftEditNumberExample(awaitingField, menuDraft)), ct);
                        return;
                    }
                    message = typed;
                }
            }
        }

        // "ok", "theek hai", a thumb or a tick is not a yes: the draft stays and is shown again.
        if (ctx.PendingOrder is { } unconfirmed && CommandParser.IsAcknowledgement(message))
        {
            await SendDraftConfirmationAsync(seller, MessageTemplates.Get("order-flow.ack.001") + "\n\n" + BuildConfirmationText(seller.PreferredLanguage, unconfirmed), ct);
            return;
        }

        // "Phir bhi save": the seller saw the short-stock warning and saves anyway.
        if (message.Trim() == ShortStockSaveTap && ctx.PendingOrder is not null) { ctx.AllowShortStock = true; message = "yes"; }

        // "Reply YES to save": only an explicit yes saves.
        if (CommandParser.IsAffirmative(message))
        {
            var pending = ctx.PendingOrder!;
            var asked = ctx.PendingOrderAskedAt;
            ctx.PendingOrder = null;
            SetState(session, ConversationState.Idle);
            // An old draft is not saved by a late "yes": the seller must see it again and confirm.
            if (!DraftConfirmation.IsFresh(asked, _clock.GetUtcNow().UtcDateTime))
            {
                await ReplyAsync(seller, MessageTemplates.Get("order-flow.011"), ct);
                return;
            }
            // An order with no product is never saved, even on an explicit yes (it would be a Rs.0 order).
            if (pending.Items.Count == 0)
            {
                await ReplyAsync(seller, MessageTemplates.Get("order-flow.empty.001", Industry(seller).MainName), ct);
                return;
            }
            // Items that are all free make a Rs.0 order: the seller fixes the price first.
            if (pending.Items.Sum(i => i.UnitPrice * i.Quantity) <= 0)
            {
                await ReplyAsync(seller, MessageTemplates.Get("order-flow.zero.001"), ct);
                return;
            }
            if (!ctx.AllowShortStock && await StockShortfallReplyAsync(seller, new[] { pending }, ct) is { } stockShort)
            {
                // Short stock does not cost the seller the draft: it stays open, and they edit the quantity or save anyway.
                ctx.PendingOrder = pending;
                SetState(session, ConversationState.AwaitingOrderConfirmation);
                await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, stockShort, new[] { ConfirmButtonLabels[1], ShortStockSaveTap }, ct);
                return;
            }
            ctx.AllowShortStock = false;
            var order = await SaveOrderFromDraftAsync(seller, pending, ct);
            RememberAutoPriceUse(ctx, pending, order);
            RememberTextDeliveryUse(ctx, pending, order);
            await ReplyAsync(seller, SavedText(seller, order, pending), ct);
            await SendOrderActionButtonsAsync(seller, order, ct);
            await AfterOrderSavedAsync(seller, session, ctx, order, ct);
            return;
        }

        if (CommandParser.TryFindAdvanceInOrderText(message, out var typedAdvance) && message.Trim().Length <= 30 && ctx.PendingOrder is { } advanceDraft)
        {
            advanceDraft.AdvancePaid = typedAdvance;
            await SendDraftConfirmationAsync(seller, await ConfirmationTextAsync(seller, advanceDraft, ct), ct);
            return;
        }

        if (CommandParser.TryParseDeliveryAmount(message, out var delivery) && ctx.PendingOrder is { } draft)
        {
            draft.DeliveryCharge = delivery;
            if (draft.TextDeliveryCharge is { } writtenCharge && delivery != writtenCharge)
            {
                draft.TextDeliveryCharge = null;
                await RetractTextDeliveryAsync(seller, ct);
            }
            draft.Total = OrderTotal(draft.Subtotal, draft.DiscountAmount, delivery);
            await SendDraftConfirmationAsync(seller, await ConfirmationTextAsync(seller, draft, ct), ct);
            return;
        }

        // "discount 300" / "discount 10%" (typed or the "🏷️ Discount 10%" tap): a discount given by hand on the goods, never on delivery.
        if (ctx.PendingOrder is { } discounted && ManualDiscount.Match(LeadingNonLetters.Replace(message.Trim(), "")) is { Success: true } dm)
        {
            if (!_features.Discounts)
            {
                // The draft stays as it was and is shown again, so its Save is still under the seller's thumb.
                await ReplyAsync(seller, MessageTemplates.Get("feature.inactive"), ct);
                await SendDraftConfirmationAsync(seller, BuildConfirmationText(seller.PreferredLanguage, discounted), ct);
                return;
            }
            var n = decimal.Parse(dm.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
            var percent = dm.Groups["pct"].Success;
            discounted.DiscountAmount = Math.Min(discounted.Subtotal, percent ? Math.Round(discounted.Subtotal * Math.Min(n, 100m) / 100m, 2) : n);
            discounted.DiscountCode = ManualDiscountCode;
            discounted.Total = OrderTotal(discounted.Subtotal, discounted.DiscountAmount, discounted.DeliveryCharge ?? 0m);
            await SendDraftConfirmationAsync(seller, BuildConfirmationText(seller.PreferredLanguage, discounted), ct);
            return;
        }

        // "Edit" keeps the draft: the seller sends only the line to change ("phone ...", "address ...", "name ..."), then the draft is shown again.
        if (message.Trim().Equals("edit", StringComparison.OrdinalIgnoreCase))
        {
            if (_features.ConfirmButtons && ctx.PendingOrder is { } toEdit) await SendDraftEditMenuAsync(seller, toEdit, ct);
            else await ReplyAsync(seller, MessageTemplates.Get("order-flow.edit.001"), ct);
            return;
        }

        if (ctx.PendingOrder is { } editing && DraftFieldEdit.Match(message.Trim()) is { Success: true } fieldEdit)
        {
            var value = fieldEdit.Groups["value"].Value.Trim();
            switch (fieldEdit.Groups["field"].Value.ToLowerInvariant())
            {
                case "phone":
                    if (!IsPlausiblePhone(value))
                    {
                        await ReplyAsync(seller, MessageTemplates.Get("order-flow.edit.002"), ct);
                        return;
                    }
                    editing.Phone = value;
                    break;
                case "address":
                    editing.Address = value;
                    break;
                case "name":
                    editing.CustomerName = value;
                    break;
                case "payment":
                    if (!DraftPaymentWords.Contains(value))
                    {
                        await ReplyAsync(seller, MessageTemplates.Get("order-flow.edit.003"), ct);
                        return;
                    }
                    editing.PaymentMethodText = value.ToLowerInvariant();
                    break;
            }
            await SendDraftConfirmationAsync(seller, BuildConfirmationText(seller.PreferredLanguage, editing), ct);
            return;
        }

        // "item 1 qty 3" / "item 2 remove": one item of the draft, totals are worked out again; nothing is saved until YES.
        if (ctx.PendingOrder is { } editingItems && DraftItemEdit.Match(message.Trim()) is { Success: true } itemEdit)
        {
            var number = int.Parse(itemEdit.Groups["n"].Value);
            if (number < 1 || number > editingItems.Items.Count)
            {
                await ReplyAsync(seller, MessageTemplates.Get("order-flow.edit.004", number, editingItems.Items.Count), ct);
                return;
            }
            var line = editingItems.Items[number - 1];
            if (itemEdit.Groups["rm"].Success)
            {
                if (editingItems.Items.Count == 1)
                {
                    await ReplyAsync(seller, MessageTemplates.Get("order-flow.edit.005"), ct);
                    return;
                }
                editingItems.Items.RemoveAt(number - 1);
            }
            else if (itemEdit.Groups["p"].Success)
            {
                // This order's price for the line only (a discount or a markup): the catalog is not touched, and a price answer given earlier no longer applies to it.
                var price = decimal.Parse(itemEdit.Groups["p"].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (price > MaxProductPrice)
                {
                    await ReplyAsync(seller, MessageTemplates.Get("order-flow.edit.021", MaxProductPrice.ToString("0", System.Globalization.CultureInfo.InvariantCulture)), ct);
                    return;
                }
                line.UnitPrice = price;
                line.StatedPrice = null;
                line.AutoPriceArm = null;
            }
            else
            {
                var quantity = int.Parse(itemEdit.Groups["q"].Value);
                if (quantity < 1 || quantity > MaxEditQuantity)
                {
                    await ReplyAsync(seller, MessageTemplates.Get("order-flow.edit.006", MaxEditQuantity), ct);
                    return;
                }
                line.Quantity = quantity;
            }
            await ApplyDiscountAsync(seller, editingItems, ct);
            await SendDraftConfirmationAsync(seller, BuildConfirmationText(seller.PreferredLanguage, editingItems), ct);
            return;
        }

        // Say again WHICH order Save would save: a bare "samajh nahi aaya" with Save / Edit / Cancel leaves the seller guessing what is waiting.
        if (ctx.PendingOrder is { } waiting)
        {
            await SendDraftConfirmationAsync(seller, MessageTemplates.Get("order-flow.056") + "\n\n" + BuildConfirmationText(seller.PreferredLanguage, waiting), ct);
            return;
        }
        await SendDraftConfirmationAsync(seller, MessageTemplates.Get("order-flow.notunderstood.001") + "\n" + ConfirmTypedHint, ct);
    }

    /// <summary>
    /// The next likely things to do with a just-saved order, as taps. The labels are plain commands ("Receipt 12", "Mark 12 shipped", "Undo"),
    /// so a tapped button is parsed like typed text. This replaces the generic shortcut bar for this turn (the message is interactive).
    /// </summary>
    private Task SendOrderActionButtonsAsync(Seller seller, Order order, CancellationToken ct) =>
        _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("order-flow.013"),
            // "#" = this order's id, even while a numbered list is open. Undo is typed ("undo"), not a button: it reverses the save.
            // "Cancel #12" asks YES before anything changes (the usual cancel step).
            new[] { $"Receipt {order.Id}", $"Mark #{order.Id} shipped", $"Cancel #{order.Id}" }, ct);

    private static string SavedText(Seller seller, Order order, PendingOrderData pending) =>
        SavedText(seller, order) + (pending.CommentLeadNumber is { } leadNumber ? $"\nLead #{leadNumber} marked CONVERTED." : "");

    private static string SavedText(Seller seller, Order order) =>
        (Lang.Normalize(seller.PreferredLanguage) == Lang.UrduScript
            ? $"✅ آرڈر محفوظ ہو گیا (#{order.Id})\nتبدیلی کے لیے: edit order {order.Id}"
            : (order.PaymentMethod == OrderPaymentMethod.Cod
                ? $"✅ Order saved as {Formatters.Status(order.Status)} (#{order.Id}) — COD."
                : $"✅ Order saved as {Formatters.Status(order.Status)} (#{order.Id}).") +
              "\n" + MessageTemplates.Get("order-flow.edit.hint", order.Id)) +
        "\n" + MessageTemplates.Get("order-flow.undo.hint");

    private async Task HandleMultiOrderConfirmationAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var drafts = ctx.MultiOrders ?? new List<PendingOrderData>();
        List<PendingOrderData> chosen;
        if (CommandParser.IsAffirmative(message)) chosen = drafts;
        else if (int.TryParse(message.Trim().TrimEnd('.'), out var n) && n >= 1 && n <= drafts.Count) chosen = new() { drafts[n - 1] };
        else
        {
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.014", drafts.Count), ct);
            return;
        }

        ctx.MultiOrders = null;
        SetState(session, ConversationState.Idle);
        if (await StockShortfallReplyAsync(seller, chosen, ct) is { } stockShort)
        {
            await ReplyAsync(seller, stockShort, ct);
            return;
        }
        // All or nothing: a failure on the second order must not leave the first one saved.
        var saved = await InSaveTransactionAsync(async () =>
        {
            var orders = new List<Order>();
            foreach (var draft in chosen) orders.Add(await SaveOrderFromDraftAsync(seller, draft, ct));
            return orders;
        }, ct);
        await ReplyAsync(seller, saved.Count == 1
            ? MessageTemplates.Get("order-flow.036", saved[0].Id)
            : MessageTemplates.Get("order-flow.037", saved.Count, string.Join(", ", saved.Select(o => $"#{o.Id}"))), ct);
        // A number saves one buyer only; say which were left out so the seller does not wait for them.
        var leftOut = drafts.Except(chosen).ToList();
        if (leftOut.Count > 0)
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.multi.leftout", leftOut.Count, string.Join(", ", leftOut.Select(d => d.CustomerName))), ct);
        foreach (var order in saved) await CheckLoyaltyThresholdAsync(seller, session, ctx, order, ct);
    }

    /// <summary>"1", "2", "2 lawn suit" or a bare price: the replies the product questions ask for.</summary>
    private static bool IsProductStepAnswer(string message) =>
        System.Text.RegularExpressions.Regex.IsMatch(message.Trim(), @"^(?:[12](?:\s+.+)?|(?:rs\.?\s*)?\d[\d,]*(?:\.\d+)?)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>10 to 13 digits (03001234567, 3001234567, 923001234567, a landline with its code) and no letters; anything else is a typo.</summary>
    internal static bool IsPlausiblePhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return false;
        var digits = phone.Count(char.IsDigit);
        return digits is >= 10 and <= 13 && !phone.Any(char.IsLetter);
    }

    /// <summary>"Chadar" and "chadar", "Lawn Suit" and "lawn suits": the same product named twice (case, a trailing s, one name inside the other).</summary>
    private static bool SameProductName(string a, string b)
    {
        static string Norm(string x) => string.Join(' ', x.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)).TrimEnd('s');
        var (x, y) = (Norm(a), Norm(b));
        return x == y || x.Contains(y) || y.Contains(x);
    }

    /// <summary>"2 pack chai patti" for a product sold per piece: a pack is one piece, unless the product has its own pack size ("1 pack = 12").</summary>
    private static bool IsPackOfOne(Product product, string own, string said) => own == "piece" && said == "pack" && ProductPack.Of(product) is null;

    private static (string Name, string Own, string Said)? UnitMismatchIn(string text, IEnumerable<PendingOrderData> drafts, List<CatalogEntry> catalog)
    {
        foreach (var (draft, item) in drafts.SelectMany(d => d.Items.Where(i => i.ProductId is not null).Select(i => (d, i))))
        {
            var name = System.Text.RegularExpressions.Regex.Escape(item.ProductName.Trim());
            var m = System.Text.RegularExpressions.Regex.Match(text, $@"(?<!\d)(?<n>\d{{1,3}})\s*(?<u>[^\W\d_]+)\s+{name}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) m = System.Text.RegularExpressions.Regex.Match(text, $@"\b{name}\s+(?<n>\d{{1,3}})\s*(?<u>[^\W\d_]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success || CommandParser.NormalizeUnit(m.Groups["u"].Value) is not { } said) continue;
            var own = CommandParser.NormalizeUnit(item.UnitType ?? "") ?? (item.UnitType ?? "piece").Trim().ToLowerInvariant();
            if (own != said && catalog.FirstOrDefault(c => c.Product.Id == item.ProductId) is { } listed && IsPackOfOne(listed.Product, own, said))
            {
                // Shown on the confirm card, so the seller sees how the pack was counted before saving.
                draft.Assumed.Add(MessageTemplates.Get("order-notes.match", $"{m.Groups["n"].Value} {m.Groups["u"].Value}", $"{item.Quantity} {own}"));
                continue;
            }
            if (own != said) return (item.ProductName, own, said);
            // "2 kg chini" for a "Chini 5 kg" listing: the same unit, but the count is whole 5 kg packs, so it would save 10 kg at two pack prices.
            // "10kg atta" drafted as one 10 kg pack is the amount asked for.
            if (item.UnitQty is > 1 && int.Parse(m.Groups["n"].Value) != item.UnitQty * item.Quantity) return (item.ProductName, $"{item.UnitQty:0.##} {own} pack", said);
        }
        return null;
    }

    private static readonly System.Text.RegularExpressions.Regex PhoneNotYetInOrder = new(
        @"\b(?:phone|number|nambar|mobile)\b[^.,;\n]{0,25}\b(?:nahi|nahin|nhi|baad|later|abhi)\b|\b(?:baad\s*mein|baad\s*me|later)\b[^.,;\n]{0,25}\b(?:phone|number)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex PhoneLaterWords = new(
        @"^\s*(?:skip|later|baad\s*mein|abhi\s*nahi|(?:phone|number|nambar|no)\b.{0,25}?\b(?:nahi|nahin|nhi|baad|later|skip)|.{0,40}\b(?:baad\s*mein|baad\s*me|bad\s*mein|later)\b.{0,30}(?:update|de\s*dun|dunga|dungi|bata|likh)|bina\s*(?:phone|number)|without\s*(?:phone|number))",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// A typed answer at the phone step that is not a phone: the interpreter (same guards as a voice note) may read it as "skip", as a phone said in words,
    /// or ask. Anything else is not acted on here: the normal "phone sahi nahi lagta" reply follows. True when this handled the message.
    /// </summary>
    private async Task<bool> TryRescuePhoneAnswerAsync(Seller seller, ConversationSession session, SessionContextData ctx, string text, CancellationToken ct)
    {
        var decision = await InterpretVoiceAsync(seller, text, ct);
        if (IsDiscardQuestion(decision))
        {
            await AskBeforeDiscardAsync(seller, session.State, ctx, ct);
            return true;
        }
        if (decision.Kind == DecisionKind.Clarify && decision.Message == MessageTemplates.Get("voice-confirm.fieldentry"))
        {
            await ReplyAsync(seller, decision.Message!, ct);
            return true;
        }
        if (decision.Kind != DecisionKind.Execute || decision.Steps.Count != 1) return false;
        var step = decision.Steps[0].Trim();
        if (step.Equals("skip", StringComparison.OrdinalIgnoreCase))
        {
            ctx.PendingOrder!.PhoneLater = true;
            ctx.PendingMissingField = null;
            await ContinueResolvingDraftAsync(seller, session, ctx, ct);
            return true;
        }
        if (step.Any(char.IsDigit) && IsPlausiblePhone(JoinSpacedPhones(step)))
        {
            await HandleOrderMissingFieldAsync(seller, session, ctx, step, ct);
            return true;
        }
        return false;
    }

    private async Task HandleOrderMissingFieldAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var pending = ctx.PendingOrder!;

        // "Chadar - 10000, cost 8500, stock 50" sent while the draft waits on "this product is not in the catalog": that IS the answer. The product is added with those details
        // and the order carries on from where it stopped (it is not dropped and the product line is not treated as a separate message).
        if (ctx.PendingMissingField is "ProductChoice" or "MappedProductName" or "NewProductPrice" && !string.IsNullOrWhiteSpace(ctx.PendingNewProductName)
            && CommandParser.TryParseProductLine(message.Trim(), out ProductLine? line) && line is not null
            && SameProductName(line.Name, ctx.PendingNewProductName!))
        {
            var added = new Product
            {
                SellerId = seller.Id, Name = ctx.PendingNewProductName!, Price = line.Price,
                UnitType = string.IsNullOrWhiteSpace(line.UnitType) ? "piece" : line.UnitType, UnitQty = line.UnitQty <= 0 ? 1 : line.UnitQty,
                CostPrice = line.Extras?.Cost, StockQty = line.Extras?.Stock, Category = line.Extras?.Category,
                Size = line.Extras?.Size, Color = line.Extras?.Color
            };
            _db.Products.Add(added);
            await _db.SaveChangesAsync(ct);
            ApplyResolvedProductToPendingItem(pending, ctx.PendingNewProductName!, new CatalogEntry(added, added.Name, Array.Empty<PriceTier>()));
            var details = new List<string> { Formatters.Money(line.Price) };
            if (line.Extras?.Cost is { } c) details.Add($"cost {Formatters.Money(c)}");
            if (line.Extras?.Stock is { } st) details.Add($"stock {st}");
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.057", added.Name, string.Join(", ", details)), ct);
            ctx.PendingNewProductName = null;
            ctx.PendingMissingField = null;
            await ContinueResolvingDraftAsync(seller, session, ctx, ct);
            return;
        }

        // A real command (e.g. "Stole - 600, cost 300") sent while the draft waits on "which product?" is not an answer: run it and keep the draft,
        // instead of searching the catalog for the command text over and over.
        if (ctx.PendingMissingField is "ProductChoice" or "MappedProductName" or "NewProductPrice" or "VariantChoice"
            && !IsProductStepAnswer(message)
            && CommandParser.TryParse(message) is { } leave
            && (ctx.PendingMissingField != "MappedProductName" || FindCatalogEntry(await LoadCatalogAsync(seller, ct), message.Trim()) is null))
        {
            // Not an answer, and not a cancel: the command runs and the unsaved draft comes back (see ConversationEngine.IntentClash.cs).
            var held = PauseDraft(session, ctx);
            ResetFlowContext(ctx);
            SetState(session, ConversationState.Idle);
            await ExecuteCommandAsync(seller, session, ctx, leave, ct);
            await ResumeDraftIfNothingStartedAsync(seller, session, ctx, held, ct);
            return;
        }

        // A list of products and prices where the phone is asked is not a phone: handle the list. The check also fits a short remark with a number
        // ("change quantity to 2"), so the draft comes back unless the list started something of its own.
        if (ctx.PendingMissingField == "Phone" && CommandParser.LooksLikeProductPriceList(message.Trim()))
        {
            var held = PauseDraft(session, ctx);
            ResetFlowContext(ctx);
            SetState(session, ConversationState.Idle);
            await HandleIdleAsync(seller, session, ctx, message, ct);
            await ResumeDraftIfNothingStartedAsync(seller, session, ctx, held, ct);
            return;
        }

        // "cancel" is offered on the phone / name question, so it must work there; so must a whole new order message sent instead of the answer.
        // "Phone abhi nahi hai, baad mein update kar dunga" / "skip": save the order without a phone (it is added later with "<naam> ka phone 0300…").
        if (ctx.PendingMissingField == "Phone" && PhoneLaterWords.IsMatch(message.Trim()) && !System.Text.RegularExpressions.Regex.IsMatch(JoinSpacedPhones(message), @"\d{10}"))
        {
            pending.PhoneLater = true;
            ctx.PendingMissingField = null;
            await ContinueResolvingDraftAsync(seller, session, ctx, ct);
            return;
        }

        if (ctx.PendingMissingField is "Phone" or "CustomerName")
        {
            var text = message.Trim();
            var newOrderInstead = ctx.PendingMissingField == "Phone" && !IsPlausiblePhone(text)
                && System.Text.RegularExpressions.Regex.IsMatch(text, @"\p{L}{3,}") && (text.Any(char.IsDigit) || text.Contains(','));
            // "Ayesha 0300…, Bilal 0312…" names the waiting customers: those are phones, not a new order.
            if (newOrderInstead && System.Text.RegularExpressions.Regex.IsMatch(JoinSpacedPhones(text), @"\d{10}")
                && new[] { ctx.PendingOrder! }.Concat(ctx.QueuedOrders ?? new List<PendingOrderData>())
                    .Any(o => !string.IsNullOrWhiteSpace(o.CustomerName) && text.Contains(o.CustomerName.Trim(), StringComparison.OrdinalIgnoreCase)))
                newOrderInstead = false;
            // A name is a few plain words: digits or several lines mean the seller sent a whole new order ("Sara 0300 1234567 / Frock 2"), not a name.
            if (ctx.PendingMissingField == "CustomerName" && (text.Any(char.IsDigit) || text.Contains('\n') || text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 5))
                newOrderInstead = true;
            // "no" / "rehne do" here may mean "skip": ask, keep the draft (the same rule as a voice note). Only a clear "cancel" abandons it.
            if (!newOrderInstead && IsAmbiguousLeave(text))
            {
                await ReplyAsync(seller, MessageTemplates.Get("voice-confirm.fieldentry"), ct);
                return;
            }
            if (CancelWords.Contains(text) || newOrderInstead)
            {
                // Words with a number only look like a new order: if none starts ("change quantity to 2"), the draft comes back.
                var paused = newOrderInstead && !CancelWords.Contains(text) ? PauseDraft(session, ctx) : null;
                ctx.PendingOrder = null;
                ctx.PendingMissingField = null;
                SetState(session, ConversationState.Idle);
                if (newOrderInstead)
                {
                    await HandleFreeformMessageAsync(seller, session, ctx, message, ct);
                    await ResumeDraftIfNothingStartedAsync(seller, session, ctx, paused, ct);
                    return;
                }
                await ReplyAsync(seller, MessageTemplates.Get("order-flow.015"), ct);
                return;
            }
        }

        // Not a phone and not a way out: let the interpreter read it with the step's context ("اس کو سکپ کر دے" = skip), instead of only rejecting it.
        if (ctx.PendingMissingField == "Phone" && !IsPlausiblePhone(JoinSpacedPhones(message.Trim())) && message.Any(char.IsLetter)
            && await TryRescuePhoneAnswerAsync(seller, session, ctx, message.Trim(), ct))
            return;

        switch (ctx.PendingMissingField)
        {
            case "ProductChoice":
            {
                // "1", or "2" optionally followed by the existing product's name ("2 lawn suit"): sellers often send both at once.
                // A tapped catalog row ("pick-product:Shirt") is the same answer as "2 Shirt".
                var typedChoice = message.Trim().StartsWith(ExistingProductRowPrefix, StringComparison.Ordinal) ? "2 " + message.Trim()[ExistingProductRowPrefix.Length..] : message;
                var choice = System.Text.RegularExpressions.Regex.Match(ChoiceAnswer.Parse(typedChoice) is { } bareAnswer ? bareAnswer.ToString() : typedChoice.Trim(), @"^([12])(?:\s+(.+))?$");
                if (choice.Success && choice.Groups[1].Value == "1" && !choice.Groups[2].Success)
                {
                    ctx.PendingMissingField = "NewProductPrice";
                    await ReplyAsync(seller, MessageTemplates.Get("order-flow.016", ctx.PendingNewProductName), ct);
                    return;
                }
                if (choice.Success && choice.Groups[1].Value == "2")
                {
                    if (choice.Groups[2].Success)
                    {
                        var choiceCatalog = await LoadCatalogAsync(seller, ct);
                        var named = FindCatalogEntry(choiceCatalog, choice.Groups[2].Value);
                        if (named is not null)
                        {
                            await LearnProductAliasAsync(seller, ctx.PendingNewProductName!, named.Product, ct);
                            ApplyResolvedProductToPendingItem(pending, ctx.PendingNewProductName!, named);
                            ctx.PendingNewProductName = null;
                            ctx.PendingMissingField = null;
                            await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                            return;
                        }
                        if (HasCustomerMarker(choice.Groups[2].Value))
                        {
                            await ReplyAsync(seller, MessageTemplates.Get("clash.notproduct"), ct);
                            return;
                        }
                        await SendExistingProductPickerAsync(seller, ctx, choice.Groups[2].Value, MessageTemplates.Get("order-flow.017", choice.Groups[2].Value), ct);
                        return;
                    }
                    await SendExistingProductPickerAsync(seller, ctx, ctx.PendingNewProductName ?? "", MessageTemplates.Get("order-flow.018"), ct);
                    return;
                }
                // Say again what 1 and 2 are, instead of leaving the seller to scroll up.
                await SendStuckGuidanceAsync(seller, MessageTemplates.Get("stuck.pending.product", ctx.PendingNewProductName ?? ""),
                    MessageTemplates.Get("order-flow.019") + "\n" + MessageTemplates.Get("stuck.howto.product"), ct);
                return;
            }

            case "NewProductPrice":
                // A price is a positive amount: "-500", "0" or "99999999999" is a typo, not a product to save.
                var read = await ReadAmountAsync(MessageTemplates.Get("order-flow.016", ctx.PendingNewProductName), message, ct);
                var price = read ?? 0m;
                if (read is null || price <= 0 || price > MaxProductPrice)
                {
                    await SendStuckGuidanceAsync(seller, MessageTemplates.Get("stuck.pending.price", ctx.PendingNewProductName), MessageTemplates.Get("stuck.howto.price"), ct);
                    return;
                }
                var product = new Product { SellerId = seller.Id, Name = ctx.PendingNewProductName!, Price = price };
                _db.Products.Add(product);
                await _db.SaveChangesAsync(ct);
                ApplyResolvedProductToPendingItem(pending, ctx.PendingNewProductName!, new CatalogEntry(product, product.Name, Array.Empty<PriceTier>()));
                await ReplyAsync(seller, MessageTemplates.Get("order-flow.021", ctx.PendingNewProductName, Formatters.Money(price)), ct);
                ctx.PendingNewProductName = null;
                ctx.PendingMissingField = null;
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;

            case "MappedProductName":
                // The reply offers "1" to add the unknown name as a new product: take it as that choice, not as a catalog search.
                if (message.Trim() == "1")
                {
                    ctx.PendingMissingField = "NewProductPrice";
                    await ReplyAsync(seller, MessageTemplates.Get("order-flow.016", ctx.PendingNewProductName), ct);
                    return;
                }
                var catalog = await LoadCatalogAsync(seller, ct);
                var typedName = message.Trim().StartsWith(ExistingProductRowPrefix, StringComparison.Ordinal) ? message.Trim()[ExistingProductRowPrefix.Length..] : message.Trim();
                var mapped = FindCatalogEntry(catalog, typedName);
                if (mapped is null && HasCustomerMarker(typedName))
                {
                    await ReplyAsync(seller, MessageTemplates.Get("clash.notproduct"), ct);
                    return;
                }
                if (mapped is null)
                {
                    await SendExistingProductPickerAsync(seller, ctx, typedName, MessageTemplates.Get("order-flow.022", typedName), ct);
                    return;
                }
                await LearnProductAliasAsync(seller, ctx.PendingNewProductName!, mapped.Product, ct);
                ApplyResolvedProductToPendingItem(pending, ctx.PendingNewProductName!, mapped);
                ctx.PendingNewProductName = null;
                ctx.PendingMissingField = null;
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;

            case "Address":
                if (!DoneOrSkip.IsMatch(message.Trim().Trim('.', '!', ' '))) pending.Address = message.Trim();
                ctx.PendingMissingField = null;
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;

            case "CustomerName":
                pending.CustomerName = message.Trim();
                ctx.PendingMissingField = null;
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;

            case "Phone":
                // "Ayesha 0300 1111111, Bilal 0312 2222222": each phone goes to the order of the customer named just before it.
                var waitingOrders = new[] { pending }.Concat(ctx.QueuedOrders ?? new List<PendingOrderData>()).Where(o => string.IsNullOrWhiteSpace(o.Phone) && !o.PaidInFull).ToList();
                var namedPhones = System.Text.RegularExpressions.Regex.Matches(message.Replace("\n", ", "), @"(?<n>\p{L}[\p{L}. ]*?)\s*[:,\-]?\s*(?<p>\+?\d[\d \-]{8,16}\d)")
                    .Select(m => (Name: m.Groups["n"].Value.Trim(' ', ',', '.'), Phone: JoinSpacedPhones(m.Groups["p"].Value).Replace("-", "")))
                    .Where(x => IsPlausiblePhone(x.Phone)).ToList();
                if (namedPhones.Count >= 2 && namedPhones.Count <= waitingOrders.Count
                    && namedPhones.All(x => waitingOrders.Any(o => string.Equals(o.CustomerName?.Trim(), x.Name, StringComparison.OrdinalIgnoreCase))))
                {
                    foreach (var x in namedPhones)
                        waitingOrders.First(o => string.Equals(o.CustomerName?.Trim(), x.Name, StringComparison.OrdinalIgnoreCase)).Phone = x.Phone;
                    ctx.PendingMissingField = null;
                    await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                    return;
                }
                // Several customers in one message: "first one X, second Y" fills this order and the queued ones in the same order.
                var phones = System.Text.RegularExpressions.Regex.Matches(JoinSpacedPhones(message), @"(?<!\d)\d{10,13}(?!\d)").Select(m => m.Value).ToList();
                var needPhone = new[] { pending }.Concat(ctx.QueuedOrders ?? new List<PendingOrderData>()).Where(o => string.IsNullOrWhiteSpace(o.Phone) && !o.PaidInFull).ToList();
                if (phones.Count >= 2 && phones.Count <= needPhone.Count)
                {
                    for (var i = 0; i < phones.Count; i++) needPhone[i].Phone = phones[i];
                    ctx.PendingMissingField = null;
                    await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                    return;
                }
                if (!IsPlausiblePhone(message))
                {
                    await ReplyAsync(seller, MessageTemplates.Get("order-flow.023"), ct);
                    return;
                }
                pending.Phone = message.Trim();
                ctx.PendingMissingField = null;
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;

            case "DeliveryChoice":
            {
                var answer = message.Trim().TrimEnd('.');
                if (pending.TextDeliveryCharge is null) { ctx.PendingMissingField = null; await ContinueResolvingDraftAsync(seller, session, ctx, ct); return; }
                if (answer is not ("1" or "2"))
                {
                    await ReplyAsync(seller, MessageTemplates.Get("order-flow.060"), ct);
                    return;
                }
                pending.DeliveryDecided = true;
                if (answer == "2")
                {
                    pending.DeliveryCharge = seller.DefaultDeliveryCharge;
                    pending.TextDeliveryCharge = null; // no longer the written charge: a later change is not a correction of it
                }
                await RecordDeliveryDecisionAsync(seller, keptWritten: answer == "1", ct);
                ctx.PendingMissingField = null;
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;
            }

            case "VariantChoice":
            {
                var answer = message.Trim().TrimEnd('.');
                var shared = pending.Items.FirstOrDefault(i => i.VariantProductIds is { Count: > 0 });
                if (shared is null) { ctx.PendingMissingField = null; await ContinueResolvingDraftAsync(seller, session, ctx, ct); return; }
                var choices = VariantChoicesOf(await LoadCatalogAsync(seller, ct), shared);
                var chosen = int.TryParse(answer, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
                    && number >= 1 && number <= choices.Count ? choices[number - 1]
                    : choices.FirstOrDefault(c => string.Equals(c.Label, answer, StringComparison.OrdinalIgnoreCase));
                if (chosen is null)
                {
                    await ReplyAsync(seller, MessageTemplates.Get("variants.003", choices.Count), ct);
                    return;
                }
                // The price the seller wrote is compared with the chosen variant, as for a product named exactly (plain per-piece listings only).
                var written = shared.WrittenPrice;
                ApplyCatalogEntry(shared, chosen);
                shared.WrittenPrice = written is not null && shared.UnitType == "piece" && shared.UnitQty == 1 ? written : null;
                if (shared.WrittenPrice is { } writtenPrice && Math.Abs(writtenPrice - shared.UnitPrice) >= 0.01m) shared.StatedPrice = writtenPrice;
                ctx.PendingMissingField = null;
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;
            }

            case "PriceChoice":
            {
                var answer = message.Trim().TrimEnd('.');
                var item = pending.Items.FirstOrDefault(i => i.StatedPrice is not null);
                if (item is null) { ctx.PendingMissingField = null; await ContinueResolvingDraftAsync(seller, session, ctx, ct); return; }
                if (answer is not ("1" or "2" or "3"))
                {
                    await ReplyAsync(seller, MessageTemplates.Get("order-flow.024"), ct);
                    return;
                }
                await ApplyPriceAnswerAsync(seller, item, answer, ct);
                await RecordPriceDecisionAsync(seller, answer, ct);
                ctx.PendingMissingField = null;
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;
            }

            case "CustomerMatch":
            {
                var answer = message.Trim().TrimEnd('.');
                if (answer != "1" && answer != "2")
                {
                    await ReplyAsync(seller, MessageTemplates.Get("order-flow.025"), ct);
                    return;
                }
                if (answer == "1" && !string.IsNullOrWhiteSpace(ctx.PendingCustomerMatchName)) pending.CustomerName = ctx.PendingCustomerMatchName;
                pending.CustomerMatchResolved = true;
                ctx.PendingCustomerMatchName = null;
                ctx.PendingMissingField = null;
                await ContinueResolvingDraftAsync(seller, session, ctx, ct);
                return;
            }

            default:
                SetState(session, ConversationState.Idle);
                ctx.PendingOrder = null;
                await ReplyAsync(seller, MessageTemplates.Get("order-flow.026"), ct);
                return;
        }
    }

    /// <summary>
    /// A saved customer with this draft's phone (last 10 digits) and a related but different name: they share a name word ("Ali" / "Muhammad Ali").
    /// Null when a customer with exactly this name exists (that one is used, as before) or when the only phone match is an unrelated name (a shared family phone).
    /// </summary>
    private async Task<Customer?> FindRelatedCustomerByPhoneAsync(Seller seller, PendingOrderData pending, CancellationToken ct)
    {
        var digits = new string((pending.Phone ?? "").Where(char.IsDigit).ToArray());
        var name = pending.CustomerName?.Trim();
        if (digits.Length < 10 || string.IsNullOrEmpty(name)) return null;
        var last10 = digits[^10..];

        var sameName = name.ToLower();
        if (await _db.Customers.AnyAsync(c => c.SellerId == seller.Id && c.Name.ToLower() == sameName, ct)) return null;

        var candidates = await _db.Customers
            .Where(c => c.SellerId == seller.Id && c.DeletedAt == null && c.Phone != null && c.Phone.EndsWith(last10))
            .OrderBy(c => c.Id).Take(5).ToListAsync(ct);

        static HashSet<string> Words(string s) => s.Split(new[] { ' ', '.', ',', '-' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 2).Select(w => w.ToLowerInvariant()).ToHashSet();
        var wanted = Words(name);
        return candidates.FirstOrDefault(c => Words(c.Name).Overlaps(wanted));
    }

    /// <summary>
    /// "Which existing product is it?" as a tap list instead of a blank "write the name": the closest names to what the seller wrote first,
    /// then the shop's most-ordered products, then the rest A-Z (9 rows), plus "new product". A tapped row arrives as the product's own name,
    /// which the name step already reads; typing a name still searches.
    /// </summary>
    /// <summary>Tapped rows carry this prefix so a product named like a command ("Catalog", "Orders") is never read as that command.</summary>
    internal const string ExistingProductRowPrefix = "pick-product:";

    private async Task SendExistingProductPickerAsync(Seller seller, SessionContextData ctx, string searchText, string body, CancellationToken ct)
    {
        ctx.PendingMissingField = "MappedProductName";
        var catalog = await LoadCatalogAsync(seller, ct);
        var labels = new List<string>();
        void AddLabel(string? label) { if (!string.IsNullOrWhiteSpace(label) && !labels.Contains(label)) labels.Add(label); }
        if (!string.IsNullOrWhiteSpace(searchText))
        {
            foreach (var near in TextDistance.Nearest(searchText, catalog.Select(c => c.Label), 3, 5)) AddLabel(near);
            foreach (var shared in WordSharingLabels(searchText, catalog)) AddLabel(shared);
        }
        var popular = await _db.OrderItems.Where(i => i.Order!.SellerId == seller.Id && i.ProductId != null)
            .GroupBy(i => i.ProductId).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(PickerProducts).ToListAsync(ct);
        foreach (var id in popular) AddLabel(catalog.FirstOrDefault(c => c.Product.Id == id)?.Label);
        foreach (var entry in catalog.OrderBy(c => c.Label, StringComparer.OrdinalIgnoreCase)) AddLabel(entry.Label);

        // Always a list, even with an empty catalog (its one row is "new product"): a body that says "neeche" must have controls below it.
        var rows = labels.Take(PickerProducts).Select(l => new MenuRow(ExistingProductRowPrefix + l, ShortenChoice(l, ListRowTitleMax))).ToList();
        rows.Add(new MenuRow("1", "➕ Naya product hai"));
        _lastReply = body;
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, body, "Product chunein", new[] { new MenuSection("Existing product", rows) }, ct);
    }

    private static void ApplyResolvedProductToPendingItem(PendingOrderData pending, string originalName, CatalogEntry entry)
    {
        var item = pending.Items.First(i => i.UnitPrice < 0 && i.ProductName == originalName);
        ApplyCatalogEntry(item, entry);
    }

    /// <summary>Taps for "separate orders or one order?": the first is answer 1, the second answer 2. Labels fit 20 characters.</summary>
    internal static readonly string[] GroupingButtonLabels = { "Alag alag orders", "1 order, sab items" };

    private Task AskGroupingAsync(Seller seller, string text, CancellationToken ct)
    {
        _lastReply = text;
        return _features.ConfirmButtons && text.Length <= MaxButtonBodyLength
            ? _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, text, GroupingButtonLabels, ct)
            : _sender.SendTextMessageAsync(seller.WhatsAppPhoneNumber, text, ct);
    }

    private async Task HandleOrderGroupingChoiceAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var pending = ctx.PendingOrder!;
        var answer = message.Trim().Equals(GroupingButtonLabels[0], StringComparison.Ordinal) ? 1
            : message.Trim().Equals(GroupingButtonLabels[1], StringComparison.Ordinal) ? 2 : ChoiceAnswer.Parse(message);

        if (answer == 2)
        {
            await ContinueResolvingDraftAsync(seller, session, ctx, ct);
            return;
        }

        if (answer == 1)
        {
            var first = pending.Items[0];
            var queued = pending.Items.Skip(1).ToList();
            ctx.PendingOrder = CopyHeader(pending);
            ctx.PendingOrder.Items.Add(first);
            ctx.QueuedSeparateOrderItems = queued;
            ctx.QueuedOrderTemplate = CopyHeader(pending);
            await ContinueResolvingDraftAsync(seller, session, ctx, ct);
            return;
        }

        await AskGroupingAsync(seller, MessageTemplates.Get("order-flow.019") + "\n\n" + MessageTemplates.Get("order-flow.003") + "\n\n" + MessageTemplates.Get("order-flow.retry.exit"), ct);
    }

    private static PendingOrderData CopyHeader(PendingOrderData source) => new()
    {
        CustomerName = source.CustomerName,
        Phone = source.Phone,
        Address = source.Address,
        PaymentMethodText = source.PaymentMethodText,
        DiscountCode = source.DiscountCode,
        OrderSource = source.OrderSource,
        DeliveryCharge = source.DeliveryCharge,
        AdvancePaid = source.AdvancePaid,
        FromScreenshot = source.FromScreenshot
    };

    private Task<Order> SaveOrderFromDraftAsync(Seller seller, PendingOrderData pending, CancellationToken ct) =>
        InSaveTransactionAsync(async () =>
        {
            var order = await SaveOrderFromDraftCoreAsync(seller, pending, ct);
            // Stock and the action log were changed in memory by the core; this save writes them with the order.
            await _db.SaveChangesAsync(ct);
            return order;
        }, ct);

    /// <summary>
    /// Runs one save as a single DB transaction: every write commits together or none does. When the caller already opened one
    /// (a multi-order save), the work joins it, so the caller's commit or rollback covers every order.
    /// </summary>
    private async Task<T> InSaveTransactionAsync<T>(Func<Task<T>> save, CancellationToken ct)
    {
        if (_db.Database.CurrentTransaction is not null) return await save();
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var result = await save();
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task<Order> SaveOrderFromDraftCoreAsync(Seller seller, PendingOrderData pending, CancellationToken ct)
    {
        var lowerName = pending.CustomerName!.ToLower();
        var sameName = await _db.Customers.Where(c => c.SellerId == seller.Id && c.Name.ToLower() == lowerName)
            .OrderBy(c => c.DeletedAt != null).ThenBy(c => c.Id).ToListAsync(ct);
        // Two customers can share a name: the phone picks one; with no phone match a lone namesake is reused, but several are never
        // guessed (the order would land on, and overwrite the phone of, the wrong person), so a new customer is made.
        var phone = pending.Phone?.Trim();
        var customer = sameName.Count == 1 ? sameName[0]
            : sameName.FirstOrDefault(c => !string.IsNullOrEmpty(phone) && c.Phone?.Trim() == phone);

        if (customer is null)
        {
            customer = new Customer { SellerId = seller.Id, Name = pending.CustomerName!, Phone = pending.Phone, Address = pending.Address };
            _db.Customers.Add(customer);
        }
        else
        {
            customer.DeletedAt = null; // a new order brings a removed customer back
            if (!string.IsNullOrWhiteSpace(pending.Phone)) customer.Phone = pending.Phone;
            if (!string.IsNullOrWhiteSpace(pending.Address)) customer.Address = pending.Address;
        }

        var order = new Order
        {
            SellerId = seller.Id,
            Customer = customer,
            Status = OrderStatus.Pending,
            PaymentMethod = ResolvePaymentMethod(pending.PaymentMethodText),
            DiscountCode = pending.DiscountAmount > 0 ? pending.DiscountCode?.ToUpperInvariant() : null,
            OrderSource = pending.OrderSource?.ToLowerInvariant(),
            Subtotal = pending.Subtotal,
            DiscountAmount = pending.DiscountAmount,
            DeliveryCharge = pending.DeliveryCharge ?? seller.DefaultDeliveryCharge,
            Total = OrderTotal(pending.Subtotal, pending.DiscountAmount, pending.DeliveryCharge ?? seller.DefaultDeliveryCharge),
            SalesTaxRate = seller.SalesTaxRate,
            CreatedAt = pending.SoldAt ?? RecordTimeUtc()
        };
        if (pending.PaidInFull)
        {
            order.Status = OrderStatus.Delivered;
            order.PaymentStatus = PaymentStatus.Paid;
            order.AmountPaid = order.Total;
            order.PaidAt = order.CreatedAt;
        }
        else if (pending.AdvancePaid is > 0 and var advance)
        {
            order.AmountPaid = Math.Min(advance, order.Total);
            if (advance >= order.Total)
            {
                order.PaymentStatus = PaymentStatus.Paid;
                order.PaidAt = DateTime.UtcNow;
            }
        }

        foreach (var item in pending.Items)
        {
            var product = item.ProductId is { } pid
                ? await _db.Products.FirstOrDefaultAsync(p => p.SellerId == seller.Id && p.Id == pid, ct)
                : await _db.Products.FirstOrDefaultAsync(p => p.SellerId == seller.Id && p.Name == item.ProductName, ct);
            order.Items.Add(new OrderItem
            {
                ProductId = item.ProductId ?? product?.Id,
                ProductNameSnapshot = item.ProductName,
                UnitPrice = item.UnitPrice,
                UnitCost = product?.CostPrice,
                Quantity = item.Quantity
            });
        }

        order.RoutedIntent = _turnRouteIntent;
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        // The votes this turn added belong to this order: a correction within the hour removes them.
        if (_turnVotes.Count > 0)
        {
            LearnedKeywordLog.LinkToOrder(_turnVotes, order.Id);
            await _db.SaveChangesAsync(ct);
        }
        if (_turnCtx is { } turnCtx) RememberOrder(turnCtx, order.Id);
        await ApplyStockChangeAsync(seller, new Dictionary<int, int>(), StockFootprint(order), ct);

        _db.ActionLogs.Add(new ActionLog
        {
            SellerId = seller.Id,
            ActionType = ActionType.OrderCreated,
            OrderId = order.Id,
            PayloadJson = "{}"
        });

        if (pending.CommentLeadId is { } leadId
            && await _db.CommentLeads.FirstOrDefaultAsync(l => l.Id == leadId && l.SellerId == seller.Id, ct) is { } lead)
        {
            lead.Status = "converted_to_order";
            lead.OrderId = order.Id;
        }

        return order;
    }

    private async Task AfterOrderSavedAsync(Seller seller, ConversationSession session, SessionContextData ctx, Order order, CancellationToken ct)
    {
        if (ctx.QueuedSeparateOrderItems is { Count: > 0 })
        {
            var next = ctx.QueuedSeparateOrderItems[0];
            ctx.QueuedSeparateOrderItems.RemoveAt(0);
            ctx.PendingOrder = CopyHeader(ctx.QueuedOrderTemplate!);
            ctx.PendingOrder.Items.Add(next);
            if (ctx.QueuedSeparateOrderItems.Count == 0)
            {
                ctx.QueuedSeparateOrderItems = null;
                ctx.QueuedOrderTemplate = null;
            }
            await CheckLoyaltyThresholdAsync(seller, null, ctx, order, ct);
            await ContinueResolvingDraftAsync(seller, session, ctx, ct);
            return;
        }

        if (ctx.QueuedOrders is { Count: > 0 })
        {
            ctx.PendingOrder = ctx.QueuedOrders[0];
            ctx.QueuedOrders.RemoveAt(0);
            if (ctx.QueuedOrders.Count == 0) ctx.QueuedOrders = null;
            await CheckLoyaltyThresholdAsync(seller, null, ctx, order, ct);
            await ContinueResolvingDraftAsync(seller, session, ctx, ct);
            return;
        }

        await CheckLoyaltyThresholdAsync(seller, session, ctx, order, ct);
        // The receipt is the next thing most sellers need after a saved order: offer it as a tap.
        SuggestNext("receipt", "orders today");
        if (session.State == ConversationState.Idle)
            await OfferFieldsButtonAsync(seller, ctx, CustomFieldEntity.Order, order.Id, $"Order #{order.Id}", ct);
    }

    /// <summary>Taps for "same order again?": the first opens the new order's slip (saved only by its own YES), the second cancels it. Labels fit 20 characters.</summary>
    internal static readonly string[] DuplicateButtonLabels = { "✅ Naya order hai", "❌ Duplicate hai" };

    /// <summary>The second tap's label before the wording was polished: a button already in a chat still arrives as this.</summary>
    private const string LegacyDuplicateCancelLabel = "❌ Galti, cancel";

    private Task AskDuplicateAsync(Seller seller, string text, CancellationToken ct)
    {
        _lastReply = text;
        return _features.ConfirmButtons && text.Length <= MaxButtonBodyLength
            ? _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, text, DuplicateButtonLabels, ct)
            : _sender.SendTextMessageAsync(seller.WhatsAppPhoneNumber, text, ct);
    }

    private async Task HandleDuplicateOrderConfirmationAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        // Two taps (or "1" / "2"). A bare YES / NO is not read as either: a stray or repeated YES must never save a second copy of an order.
        var choice = message.Trim();
        var answer = choice.Equals(DuplicateButtonLabels[0], StringComparison.Ordinal) ? 1
            : choice.Equals(DuplicateButtonLabels[1], StringComparison.Ordinal) || choice.Equals(LegacyDuplicateCancelLabel, StringComparison.Ordinal) ? 2 : ChoiceAnswer.Parse(choice);
        // "no" / "cancel" / "nahi" / "band karo" are a refusal, never a save: they drop the duplicate the same as the second button (a bare YES still saves nothing).
        if (answer is null && (CommandParser.IsNegative(choice) || CancelWords.Contains(choice) || StopPhrase.IsMatch(choice))) answer = 2;
        if (answer == 1)
        {
            // "It is new" is not "save it": the seller has not seen the items or the total yet, so the normal slip comes next.
            ctx.PendingOrder!.DuplicateAccepted = true;
            await ContinueResolvingDraftAsync(seller, session, ctx, ct);
            return;
        }

        if (answer == 2)
        {
            ctx.PendingOrder = null;
            SetState(session, ConversationState.Idle);
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.027"), ct);
            return;
        }

        if (CommandParser.TryParse(message) is { Kind: CommandKind.Help or CommandKind.Menu } command)
        {
            await ExecuteCommandAsync(seller, session, ctx, command, ct);
            return;
        }

        await AskDuplicateAsync(seller, MessageTemplates.Get("order-flow.dup.retry"), ct);
    }

    /// <summary>
    /// The AI words its clarification options freely ("category details", "inventory status"); when one clearly names a read-only report, the typed command that
    /// answers it, so a tap shows data instead of a neutral prompt. Never maps to anything that changes data.
    /// </summary>
    internal static string? ClarificationOptionCommand(string option)
    {
        static bool Has(string text, params string[] words) => words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

        if (Has(option, "category", "categories", "کیٹیگری") && !Has(option, "sale", "bikri", "سیل")) return MessageTemplates.Get("order-flow.042");
        if (Has(option, "category", "categories", "کیٹیگری")) return MessageTemplates.Get("order-flow.043");
        if (Has(option, "inventory", "stock", "اسٹاک")) return "stock";
        if (Has(option, "sales report", "sale report", "summary", "hisaab")) return "today's summary";
        if (Has(option, "latest products", "products", "catalog", "product list")) return "catalog";
        return null;
    }

    /// <summary>The AI writes the options freely, so the reply is picked from the option's wording; unrecognised wording gets a neutral prompt, never an order prompt.</summary>
    private static string ClarificationChoiceReply(string option, IndustryProfile shop)
    {
        static bool Has(string text, params string[] words) => words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

        if (Has(option, "status", "order update"))
            return MessageTemplates.Get("order-flow.044");
        if (Has(option, "order dena", "naya order", "order add", "new order"))
            return MessageTemplates.Get("order-flow.045", shop.MainName, shop.SecondName);
        if (Has(option, "product", "poochna", "puchna", "sawal"))
            return MessageTemplates.Get("order-flow.046");
        return MessageTemplates.Get("order-flow.047");
    }

    // The AI sometimes offers the order draft's own buttons (Save / Edit / Cancel) as choices for an unrelated question. Those mean nothing here.
    internal static List<string> UsableClarificationOptions(IEnumerable<string> options)
    {
        var usable = options.Where(o => !ConfirmButtonLabels.Contains(o.Trim())).ToList();
        return usable.Count > 0 ? usable : DefaultClarificationOptions.ToList();
    }

    private async Task AskClarificationAsync(Seller seller, ConversationSession session, SessionContextData ctx, string question, List<string> options, CancellationToken ct,
        string? learnFromMessage = null)
    {
        options = UsableClarificationOptions(options);
        ctx.ClarificationOptions = options;
        ctx.GuidedTurn = null; // these options are commands, not a guided question's picks
        SetState(session, ConversationState.AwaitingClarificationChoice);
        // A tap sends the command itself when the option is one ("create discount"), otherwise its number (handled by HandleClarificationChoiceAsync).
        var choices = options.Select((o, i) => new ChoiceOption(o, CommandParser.TryParse(o) is not null ? o : (i + 1).ToString())).ToList();
        // A tap on a command option teaches the words of the message it was asked about (the same learning as the other taps).
        if (learnFromMessage is not null && options.Count > 0)
            await OfferTapLearningAsync(seller, session, ctx, learnFromMessage, options.Where(o => CommandParser.TryParse(o) is not null).ToList(), ct);
        // The seller sees what the bot understood, above the choices (so a wrong reading is visible at once).
        var shown = learnFromMessage is null ? question : MessageTemplates.Get("understood.001", learnFromMessage) + "\n\n" + question;
        await SendChoicesAsync(seller.WhatsAppPhoneNumber, shown, choices, ct);
    }

    private async Task HandleClarificationChoiceAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        // The taps of "which did you mean?" for a message the model was not sure about (ConversationEngine.ActionChoice.cs).
        if (await TryHandleActionChoiceAsync(seller, session, ctx, message, ct)) return;
        // A guided question's taps ("#12", "@5") fill the stored action; they are not commands ("#12" alone would only show the order).
        if (await TryHandleGuidedChoiceAsync(seller, session, ctx, message, ct)) return;
        var options = ctx.ClarificationOptions ?? DefaultClarificationOptions.ToList();

        if (CommandParser.TryParse(message) is { } command)
        {
            LearnPhrase(ctx, ctx.ClarifiedText, message);
            ctx.ClarifiedText = null;
            ctx.ClarificationOptions = null;
            SetState(session, ConversationState.Idle);
            await ExecuteCommandAsync(seller, session, ctx, command, ct);
            return;
        }

        // A number, or the option's own text (a tap on a voice question's button sends its text).
        var pick = int.TryParse(message.Trim(), out var typedNumber) && typedNumber >= 1 && typedNumber <= options.Count
            ? typedNumber
            : options.FindIndex(o => string.Equals(o, message.Trim(), StringComparison.OrdinalIgnoreCase)) + 1;
        // Not a number: "doosra wala" / "status wala" in words. The AI reads which option it means, quoting the words (flag DynamicAnswers); otherwise the old flow below.
        if (pick < 1 && await TryReadChoiceAsync(DescribeVoiceSituation(seller, ctx), options, message, ct) is { } byMeaning) pick = byMeaning;
        if (pick >= 1)
        {
            ctx.ClarificationOptions = null;
            SetState(session, ConversationState.Idle);
            var chosen = options[pick - 1];
            // Keyword-clarification options are typed commands: run the one picked.
            if ((CommandParser.TryParse(chosen) ?? CommandParser.TryParse(ClarificationOptionCommand(chosen) ?? "")) is { } chosenCommand)
            {
                LearnPhrase(ctx, ctx.ClarifiedText, CommandParser.TryParse(chosen) is not null ? chosen : ClarificationOptionCommand(chosen));
                ctx.ClarifiedText = null;
                await ExecuteCommandAsync(seller, session, ctx, chosenCommand, ct);
                return;
            }
            await ReplyAsync(seller, ClarificationChoiceReply(chosen, Industry(seller)), ct);
            return;
        }

        // Not a number: the seller moved on (e.g. pasted the actual order) — handle it as a fresh message.
        ctx.ClarificationOptions = null;
        SetState(session, ConversationState.Idle);
        await HandleFreeformMessageAsync(seller, session, ctx, message, ct);
    }

    /// <summary>
    /// Screen 26: when a new order is the customer's Nth (loyalty threshold), offer the loyalty discount on it.
    /// With no session (mid-queue / form submission) it only informs.
    /// </summary>
    private async Task CheckLoyaltyThresholdAsync(Seller seller, ConversationSession? session, SessionContextData ctx, Order order, CancellationToken ct)
    {
        if (IsOutOfMvp(CommandKind.CreateLoyalty) || !_features.Loyalty) return; // a rule saved before the MVP cut must not offer a discount the seller can no longer manage
        var rule = await _db.LoyaltyRules.FirstOrDefaultAsync(r => r.SellerId == seller.Id && r.IsActive, ct);
        if (rule is null || rule.OrderThreshold <= 0) return;

        var orderCount = await _db.Orders.CountAsync(o => o.CustomerId == order.CustomerId && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned, ct);
        if (orderCount == 0 || orderCount % rule.OrderThreshold != 0) return;

        var customer = await _db.Customers.FindAsync(new object?[] { order.CustomerId }, ct);
        var text = MessageTemplates.Get("order-flow.052", customer?.Name, Formatters.Ordinal(orderCount), $"{rule.DiscountPercent:0.##}");
        if (session is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.028", text), ct);
            return;
        }

        ctx.LoyaltyOrderId = order.Id;
        ctx.LoyaltyDiscountPercent = rule.DiscountPercent;
        SetState(session, ConversationState.AwaitingLoyaltyDiscountConfirmation);
        await ReplyAsync(seller, MessageTemplates.Get("order-flow.029", text), ct);
    }

    private async Task HandleLoyaltyDiscountConfirmationAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var orderId = ctx.LoyaltyOrderId;
        var percent = ctx.LoyaltyDiscountPercent ?? 0;
        ctx.LoyaltyOrderId = null;
        ctx.LoyaltyDiscountPercent = null;
        SetState(session, ConversationState.Idle);

        if (!CommandParser.IsAffirmative(message))
        {
            if (CommandParser.TryParse(message) is { } command)
            {
                await ExecuteCommandAsync(seller, session, ctx, command, ct);
                return;
            }
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.030"), ct);
            return;
        }

        var order = await _db.Orders.Include(o => o.Customer).FirstOrDefaultAsync(o => o.Id == orderId && o.SellerId == seller.Id, ct);
        if (order is null) return;

        var off = Math.Round((order.Total - order.DeliveryCharge) * percent / 100m, 0);
        order.DiscountAmount += off;
        order.Total = Math.Max(0, order.Total - off);
        order.DiscountCode ??= "LOYALTY";
        await ReplyAsync(seller, MessageTemplates.Get("order-flow.031", order.Customer?.Name, Formatters.Money(off), Formatters.Money(order.Total)), ct);
    }

    /// <summary>Screen 10d: the merchant relays how a buyer felt ("ayesha bahut khush thi order se").</summary>
    private async Task SaveCustomerFeedbackAsync(Seller seller, AiCustomerFeedback feedback, CancellationToken ct)
    {
        var lower = feedback.CustomerName.ToLower();
        var order = await _db.Orders.Include(o => o.Customer)
            .Where(o => o.SellerId == seller.Id && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.Customer!.Name.ToLower() == lower)
            .OrderByDescending(o => o.CreatedAt).FirstOrDefaultAsync(ct);

        _db.CustomerFeedbacks.Add(new CustomerFeedback
        {
            SellerId = seller.Id,
            OrderId = order?.Id,
            CustomerName = order?.Customer?.Name ?? feedback.CustomerName,
            Text = feedback.Text,
            Sentiment = feedback.Sentiment?.ToLowerInvariant()
        });

        await ReplyAsync(seller, order is null
            ? MessageTemplates.Get("order-flow.038", feedback.CustomerName)
            : MessageTemplates.Get("order-flow.039", order.Id, order.Customer?.Name), ct);
    }

    // Choice / confirmation states: a stray message should be understood, not matched against a word list. Left out: setup / guide, the reset and payment-subscription
    // confirmations (a wrong guess there costs more than a repeated question), the voice confirmation (own handler at the top) and the free-text modes (discount details,
    // business info, payment method, support reply edit, order edit, receipt design), whose answers can be anything and which already let a real command leave.
    private static readonly HashSet<ConversationState> AiRoutedStates = new()
    {
        ConversationState.AwaitingOrderConfirmation, ConversationState.AwaitingOrderMissingFields, ConversationState.AwaitingOrderGroupingChoice,
        ConversationState.AwaitingMultiOrderConfirmation, ConversationState.AwaitingClarificationChoice, ConversationState.AwaitingCancelConfirmation,
        ConversationState.AwaitingBulkStatusConfirmation, ConversationState.AwaitingDuplicateOrderConfirmation, ConversationState.AwaitingCodCollectedConfirmation,
        ConversationState.AwaitingRuntimeFilterChoice, ConversationState.AwaitingCustomDateRange, ConversationState.AwaitingBroadcastChannelChoice,
        ConversationState.AwaitingBroadcastAudienceChoice, ConversationState.AwaitingReceiptOrderChoice, ConversationState.AwaitingDeleteCustomerConfirmation, ConversationState.AwaitingLoyaltyDiscountConfirmation,
        ConversationState.AwaitingSupportReplyConfirmation, ConversationState.AwaitingSupportQueryPick,
        ConversationState.AwaitingImportConfirmation
    };

    // Free-text modes: the answer can be anything, so the AI is only asked about a long reply, and only a clear "new order" / "cancel" leaves the mode ("other" stays).
    private static readonly HashSet<ConversationState> AiRoutedFreeTextStates = new()
    {
        ConversationState.AwaitingDiscountDetails, ConversationState.AwaitingBusinessInfo, ConversationState.AwaitingSupportReplyEdit,
        ConversationState.AwaitingPaymentMethodInput, ConversationState.AwaitingOrderEdit, ConversationState.AwaitingReceiptDesign
    };

    private sealed record PausedDraft(PendingOrderData Draft, List<PendingOrderData>? Queued, ConversationState State, string? Missing, string? NewName);

    /// <summary>The open order draft, remembered before another message is handled in its place; null when there is none.</summary>
    private static PausedDraft? PauseDraft(ConversationSession session, SessionContextData ctx) =>
        session.State is ConversationState.AwaitingOrderConfirmation or ConversationState.AwaitingOrderMissingFields && ctx.PendingOrder is { } draft
            ? new PausedDraft(draft, ctx.QueuedOrders, session.State, ctx.PendingMissingField, ctx.PendingNewProductName)
            : null;

    /// <summary>Nothing new was started by the other message: the paused order comes back and its next question is asked again.</summary>
    private async Task ResumeDraftIfNothingStartedAsync(Seller seller, ConversationSession session, SessionContextData ctx, PausedDraft? paused, CancellationToken ct)
    {
        if (paused is null || session.State != ConversationState.Idle || ctx.PendingOrder is not null
            || ctx.PendingProductJson is not null || ctx.PendingPriceProducts is { Count: > 0 }) return;
        ctx.PendingOrder = paused.Draft;
        ctx.QueuedOrders = paused.Queued;
        ctx.PendingMissingField = paused.Missing;
        ctx.PendingNewProductName = paused.NewName;
        SetState(session, paused.State);
        await ReplyAsync(seller, MessageTemplates.Get("order-flow.058", paused.Draft.CustomerName ?? ""), ct);
        await ContinueResolvingDraftAsync(seller, session, ctx, ct);
    }

    /// <summary>
    /// The bot waits for an answer (any of <see cref="AiRoutedStates"/>) and the reply is not an obvious one (yes / no / a number / a phone / one or two words): the AI, told what the
    /// bot asked, says whether the reply answers it, is a new request (an order, a command, a question) or means "stop". Anything that is not an answer leaves the question and the
    /// message is handled as a fresh one, so nobody is trapped by a question or has their message swallowed. Money-changing steps still end in the usual YES; with no AI, or when it
    /// says "answer", the reply is handled exactly as before.
    /// </summary>
    private async Task<bool> TryRouteMidFlowReplyAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var freeText = AiRoutedFreeTextStates.Contains(session.State);
        if (!freeText && !AiRoutedStates.Contains(session.State)) return false;
        if (session.State == ConversationState.AwaitingOrderMissingFields && (ctx.PendingOrder is null
            || ctx.PendingMissingField is not ("Phone" or "CustomerName"))) return false;

        var text = message.Trim();
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        var obvious = IsTapped(text) || IsPlausiblePhone(text) || CommandParser.IsAffirmative(text) || CommandParser.IsNegative(text) || CommandParser.IsAcknowledgement(text)
            || CancelWords.Contains(text) || (text.Length <= 3 && text.All(char.IsDigit))
            || (words <= 2 && !text.Any(char.IsDigit) && !text.Contains('\n') && ctx.PendingMissingField != "Phone")
            || Array.IndexOf(ConfirmButtonLabels, text) >= 0;
        if (obvious || (freeText && (words < 4 || CommandParser.TryParse(text) is not null))) return false;

        // A typed command at a pure YES / NO step is a new request, whatever the AI says (or with no AI): reading it as NO would drop it.
        var route = TypedParkStates.Contains(session.State) && !freeText && CommandParser.TryParse(text) is not null
            ? "other"
            : await _ai.ClassifyMidFlowReplyAsync(DescribeVoiceSituation(seller, ctx), message, ct);
        if (route == "skip" && ctx.PendingMissingField == "Phone" && ctx.PendingOrder is { } noPhone)
        {
            noPhone.PhoneLater = true;
            ctx.PendingMissingField = null;
            await ContinueResolvingDraftAsync(seller, session, ctx, ct);
            return true;
        }
        if (route is not ("new_order" or "cancel" or "other") || (freeText && route == "other")) return false;
        LogNotUnderstood("router-" + route, session.State, message);
        if (route == "cancel" && HasUnsavedWork(session.State, ctx))
        {
            await AskBeforeDiscardAsync(seller, session.State, ctx, ct);
            return true;
        }

        // A side question or command in the middle of an order ("Ayesha ka phone kya hai?", "aaj ka hisaab") PAUSES the order: it is answered, then the order carries on.
        // "new_order" too: if it turns out to start nothing, the draft it was read over comes back.
        var pausedDraft = route is "other" or "new_order" ? PauseDraft(session, ctx) : null;
        _draftPutOnHold = route == "other" && pausedDraft is not null;

        if (route == "cancel") await RetractAutoPricesAsync(seller, ctx.PendingOrder, ct);
        ResetFlowContext(ctx);
        SetState(session, ConversationState.Idle);
        if (route == "cancel")
        {
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.015"), ct);
            return true;
        }
        await HandleIdleAsync(seller, session, ctx, message, ct);

        await ResumeDraftIfNothingStartedAsync(seller, session, ctx, pausedDraft, ct);
        return true;
    }
}

using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

public partial class ConversationEngine
{
    private static readonly Regex LooseProductLine = new(@"^(.+?)\s*[-–—:=]\s*(?:rs\.?|pkr)?\s*(\d+(?:\.\d+)?)\s*(?:/-|rs\.?|rupay|rupees|pkr)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex InstagramHandle = new(@"@[A-Za-z0-9._]{2,30}", RegexOptions.Compiled);

    // A Pakistani mobile number in any common spelling (0300-1234567, 03001234567, +92 300 1234567) — its presence
    // means the text is an order/customer detail, never a "name - price" catalog line.
    private static readonly Regex PhoneNumber = new(@"(?<!\d)(?:\+?92[-\s]?|0)3\d{2}[-\s]?\d{7}(?!\d)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BrokenPriceLine = new(@"^(?<name>[^\d\n:=—–-]{2,40}?)\s*[-–—=:]\s*(?<v>[^\n]*)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Trailing "add" instruction a voice rewrite can keep after the price: "Suit - 500, catalog mein add kar dein", "Silk Suit - 800 product ke taur par add kar do".
    private static readonly Regex AddFiller = new(
        @"[\s,;.]*(?:(?:(?:catalog|catalogue|product|products|list|dukan|dukaan)\s+(?:mein|me|mai)|product\s+ke\s+(?:taur|tor)\s+par)\s+)?(?:add|ad)\s+(?:kar\s*)?(?:do|dein|den|karo|kardo|kardein)[\s.!]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // "frock price 1800": the price word is not part of the product name, so it becomes "frock - 1800".
    private static readonly Regex PriceWordBeforeAmount = new(
        @"^(.+?)(?:\s+(?:ki|ka|ke|کی|کا|کے))?\s+(?:price|rate|qeemat|keemat|kimat|قیمت|ریٹ)\s*[-–—:=]?\s*(?=(?:rs\.?\s*)?\d[\d.,]*\s*(?:/-|rs\.?|rupay|rupees|pkr)?\s*$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Onboarding accepts any "name - price" (digits allowed in the name, e.g. "Suit 2pc - 3500"), also with ":"/"=" or an Rs/PKR marker.
    internal static ProductLine? ParseLooseProductLine(string line)
    {
        if (PhoneNumber.IsMatch(line)) return null;
        line = CommandParser.NormalizeProductPriceText(line);
        // "address mein" is a mis-heard "catalog mein": it only matters when it trails the price like the other filler.
        line = AddFiller.Replace(Regex.Replace(line, @"[\s,;]+address\s+(?:mein|me|mai)\b", ""), "");
        line = PriceWordBeforeAmount.Replace(line, "$1 - ");
        var m = LooseProductLine.Match(line);
        if (m.Success) return CommandParser.SplitUnit(m.Groups[1].Value, decimal.Parse(m.Groups[2].Value));
        if (CommandParser.TryParseSpacedProductLine(line, out ProductLine? spaced)) return spaced;
        return TryParseNaturalPriceSentence(line);
    }

    // "Suit ki price 3500 rakho", "سوٹ کی قیمت ساڑھے تین ہزار روپے رکھو": a product and its price said as a sentence, not as "naam - price".
    private static readonly Regex NaturalPriceSentence = new(
        @"^\s*(?<name>.+?)\s+(?:ki|ka|ke|کی|کا|کے)\s+(?:price|rate|qeemat|keemat|kimat|قیمت|ریٹ)\s+(?<rest>.+?)\s*[.۔!]*\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex NaturalPriceVerb = new(
        @"(?:rakho|rakh\s+do|rakhein|rakhen|rakh\s+dein|hai|hain|set|likho|likh\s+do|likh\s+dein|likhein|likhen|likhlein|likhlo|likhdo|lakhdo|daal\s+do|dal\s+do|daal\s+dein|daaldo|kar\s+do|kar\s+dein|kardo|kardein|krdo|krdein|رکھو|رکھیں|رکھ\s+دو|رکھ\s+دیں|ہے|ہیں|لکھو|کر\s+دو)\s*[.۔!]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // "Shawl - teen hazar do sau": the price after the dash written in number words (no digits at all).
    private static readonly Regex SpokenDashPrice = new(@"^(?<name>[^\d]{2,50}?)\s*[-–—:=]\s*(?<rest>[^\d]+?)[.!]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly HashSet<string> PriceFiller = new(StringComparer.OrdinalIgnoreCase) { "rupay", "rupaye", "rupees", "rupee", "rupia", "rupiya", "rupe", "rs", "rp", "rps", "pkr", "ka", "ki", "hai", "ke", "روپے", "کا", "ہے" };
    private static readonly Regex WordToken = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Only number words, multipliers (sau, hazar, lakh) and a currency/filler word are allowed after the dash, and they must add up to exactly one amount.</summary>
    private static ProductLine? TryParseSpokenDashPrice(string line)
    {
        var m = SpokenDashPrice.Match(line);
        if (!m.Success || PhoneNumber.IsMatch(line)) return null;
        var rest = m.Groups["rest"].Value;
        var tokens = WordToken.Matches(rest).Select(t => t.Value).ToList();
        if (tokens.Count == 0 || !tokens.All(t => SpokenNumbers.IsNumberWord(t) || SpokenNumbers.IsMultiplier(t) || PriceFiller.Contains(t))) return null;
        var amounts = SpokenNumbers.Amounts(rest);
        var name = m.Groups["name"].Value.Trim();
        return amounts.Count == 1 && name.Length > 0 ? CommandParser.SplitUnit(name, amounts.First()) : null;
    }

    /// <summary>Exactly one amount (digits or spoken words, 100 or more) and a closing verb are required; anything else is not a price sentence.</summary>
    private static ProductLine? TryParseNaturalPriceSentence(string line)
    {
        if (TryParseSpokenDashPrice(line) is { } spoken) return spoken;
        var m = NaturalPriceSentence.Match(line);
        if (!m.Success || PhoneNumber.IsMatch(line)) return null;
        var rest = m.Groups["rest"].Value;
        var amounts = SpokenNumbers.Amounts(rest);
        if (amounts.Count != 1 || !NaturalPriceVerb.IsMatch(rest)) return null;
        var name = m.Groups["name"].Value.Trim();
        if (name.Length == 0 || name.Length > 60) return null;
        return CommandParser.SplitUnit(name, amounts.First());
    }

    /// <summary>
    /// One line is one product, but "Lawn Suit - 3500; Frock - 1800" may hold several separated by ';'.
    /// A line that parses whole (including "cost 300; stock 10" details) is never split.
    /// </summary>
    private static IEnumerable<ProductLine?> ExpandProductLine(string line)
    {
        if (CommandParser.TryParseProductLine(line, out ProductLine? whole))
        {
            yield return whole;
            yield break;
        }

        var parts = line.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            yield return ParseLooseProductLine(line);
            yield break;
        }

        foreach (var part in parts)
            yield return CommandParser.TryParseProductLine(part, out ProductLine? p) ? p : ParseLooseProductLine(part);
    }

    /// <summary>
    /// A real order text typed while onboarding is still open ("Ayesha 2 lawn suit aur 1 frock, 0300-1234567, Lahore, ...").
    /// Instead of rejecting it, treat it as an implicit "skip" of the rest of setup and hand it to the normal order flow —
    /// which already saves the customer and walks through adding unmatched products to the catalog.
    /// <paramref name="requirePhoneHint"/> avoids an AI call on steps where free text is normally something else (business name, city...).
    /// </summary>
    private async Task<bool> TryOrderDuringOnboardingAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message,
        bool requirePhoneHint, CancellationToken ct, OnboardingProbe? probe = null)
    {
        var hasPhone = PhoneNumber.IsMatch(message);
        if (requirePhoneHint && !hasPhone && !await LooksLikeBasicActionAsync(seller, message, ct)) return false;

        var catalog = await LoadCatalogAsync(seller, ct);
        var analysis = await _ai.AnalyzeMessageAsync(AiContext(seller, catalog, ctx), message, ct);
        if (probe is not null) probe.Analysis = analysis;
        if (analysis.AiUnavailable && hasPhone)
        {
            // Looks like an order but the AI can't read it right now — say so instead of the misleading format hint.
            await ReplyAsync(seller,
                MessageTemplates.Get("onboarding.001"), ct);
            return true;
        }

        // A buyer named without an order: "naya client Muhammad Ali, address Model Town Lahore".
        if (analysis is { Intent: "add_customer", NewCustomer: { } buyer })
        {
            var savedBuyer = await SaveNewCustomerAsync(seller, buyer, ct);
            if (!await EndSetupAfterCustomerAsync(seller, session, savedBuyer, ct))
                await RepromptOnboardingStepAsync(seller, session, savedBuyer, ct);
            return true;
        }

        if (!analysis.IsOrderAttempt || analysis.Order is null) return false;
        // Without a buyer phone only a clear order counts (a named buyer and items): "mere paas 4 lawn suit hain, 3500" is the seller's own stock.
        if (!hasPhone && (!NamedBuyerInMessage(analysis.Order.CustomerName, message) || analysis.Order.Items.Count == 0)) return false;

        seller.OnboardingComplete = true;
        StartTrial(seller);
        SetState(session, ConversationState.Idle);
        await ReplyAsync(seller,
            MessageTemplates.Get("onboarding.002", TrialStartedText(seller)), ct);
        TakeMoneyFromWords(analysis, message);
        await HandleAnalysisAsync(seller, session, ctx, analysis, catalog, fromScreenshot: false, ct);
        return true;
    }

    /// <summary>Carries the AI analysis made while probing for an order, so the add-product step does not ask the AI twice.</summary>
    private sealed class OnboardingProbe
    {
        public AiMessageAnalysis? Analysis { get; set; }
    }

    /// <summary>
    /// A setup step normally expects a short answer (a shop name, a city, a number). A message with an order / customer word, one that names a product
    /// already in the catalog next to another word ("Ali Frock"), or a longer one (4+ words, or digits) may instead be one of the three basics
    /// (add a product, a customer or an order), so it is worth one AI read. A plain name or city never is.
    /// </summary>
    private async Task<bool> LooksLikeBasicActionAsync(Seller seller, string message, CancellationToken ct)
    {
        var text = message.Trim();
        if (text.Length < 5 || IsTapped(text) || InstagramHandle.IsMatch(text)) return false;
        if (BasicActionCue.IsMatch(text)) return true;

        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (text.Length >= 12 && (words.Length >= 4 || (words.Length >= 2 && text.Any(char.IsDigit)))) return true;
        if (words.Length < 2) return false;

        var productNames = await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive).Select(p => p.Name).ToListAsync(ct);
        var productWords = productNames
            .SelectMany(n => n.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Select(w => w.Trim('(', ')', ',', '.', '-')).Where(w => w.Length >= 3)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return words.Any(w => productWords.Contains(w.Trim('(', ')', ',', '.', '-')));
    }

    private static readonly Regex BasicActionCue = new(
        @"\b(?:order|client|customer|gahak|grahak|ko|chahiye|chahiyen|bhej\w*|dena|send|parcel|deliver\w*)\b|\bke\s+liye\b|گاہک|کلائنٹ|کسٹمر|آرڈر|چاہیے|بھیج",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> NotABuyerName = new(StringComparer.OrdinalIgnoreCase)
    {
        "mere", "mera", "meri", "main", "mein", "mujhe", "hum", "hamare", "hamara", "apna", "apne", "my", "me", "i", "we", "our",
        "میرے", "میرا", "میری", "میں", "ہم", "ہمارے"
    };

    /// <summary>True when the buyer the model found is a name the seller really wrote ("Ayesha ko 2 Frock"), not a pronoun and not invented.</summary>
    private static bool NamedBuyerInMessage(string? buyer, string message)
    {
        var name = buyer?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length < 2 || NotABuyerName.Contains(name)) return false;
        return message.Contains(name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// "Frock - 1800" at any setup step: the product is saved (after YES with Features:ProductConfirmation, as after setup), then the step's own
    /// question is asked again.
    /// </summary>
    private async Task<bool> TrySaveProductDuringOnboardingAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        if (PhoneNumber.IsMatch(message) || !CommandParser.TryParseProductLine(message, out ProductLine? line) || line is null) return false;
        if (_features.ProductConfirmation)
        {
            // The step's question follows the YES / NO (TryHandlePendingProductAsync).
            await AskProductConfirmationAsync(seller, ctx, new[] { line }, ct);
            return true;
        }
        if ((await UpsertProductAsync(seller, line, ct)).Product is not { } listed) return false;
        await _db.SaveChangesAsync(ct);
        await RepromptOnboardingStepAsync(seller, session,
            MessageTemplates.Get("onboarding.028", Formatters.ProductLabel(listed), Formatters.Money(listed.Price), ProductDetailsText(listed)), ct);
        return true;
    }

    /// <summary>Sends <paramref name="text"/> (if any) and then the question of the setup step the seller is still on.</summary>
    private async Task RepromptOnboardingStepAsync(Seller seller, ConversationSession session, string? text, CancellationToken ct)
    {
        switch (session.State)
        {
            case ConversationState.OnboardingBusinessName:
                await ReplyAsync(seller, (text is null ? "" : text + "\n\n") + MessageTemplates.Get("onboarding.033"), ct);
                return;
            case ConversationState.OnboardingOptionalDetails:
                await ReplyAsync(seller, (text is null ? "" : text + "\n\n") + MessageTemplates.Get("onboarding.035"), ct);
                return;
            case ConversationState.OnboardingIndustry:
                if (text is not null) await ReplyAsync(seller, text, ct);
                await AskIndustryAsync(seller, null, ct);
                return;
            default:
                await SendAddProductChoicesAsync(seller, text!, ct);
                return;
        }
    }

    /// <summary>
    /// A customer saved while the catalog step waits and a product is already saved: the step is done, so setup ends here (no "done" needed).
    /// Returns false when setup does not end, and the caller keeps its own reply.
    /// </summary>
    private async Task<bool> EndSetupAfterCustomerAsync(Seller seller, ConversationSession session, string saved, CancellationToken ct)
    {
        if (session.State != ConversationState.OnboardingAddProduct || !await _db.Products.AnyAsync(p => p.SellerId == seller.Id && p.IsActive, ct)) return false;
        await ReplyAsync(seller, saved, ct);
        await CompleteSetupAsync(seller, session, skipped: false, ct);
        return true;
    }

    private async Task<string> SaveNewCustomerAsync(Seller seller, AiNewCustomer buyer, CancellationToken ct)
    {
        var name = buyer.Name.Trim();
        if (await _db.Customers.AnyAsync(c => c.SellerId == seller.Id && c.DeletedAt == null && c.Name.ToLower() == name.ToLower(), ct))
            return MessageTemplates.Get("onboarding.038", name);


        var phone = buyer.Phone?.Trim();
        _db.Customers.Add(new Customer
        {
            SellerId = seller.Id,
            Name = name,
            Phone = IsPlausiblePhone(phone) ? phone : null,
            Address = buyer.Address?.Trim(),
            City = buyer.City?.Trim()
        });
        await _db.SaveChangesAsync(ct);
        return MessageTemplates.Get("onboarding.037", name);
    }

    /// <summary>The answer to the setup question: "counter" (shop only) or "delivery"; null when the text is not an answer.</summary>
    internal static string? ReadSalesMode(string message)
    {
        var text = message.Trim();
        bool Has(params string[] phrases) => phrases.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
        // Delivery first: "dukan par bhi aur delivery bhi" also names the shop.
        if (text.Equals("sales-delivery", StringComparison.OrdinalIgnoreCase)
            || Has("delivery bhi", "+ delivery", "in-store and delivery", "ڈیلیوری بھی", "+ ڈیلیوری")) return "delivery";
        if (text.Equals("sales-counter", StringComparison.OrdinalIgnoreCase)
            || Has("sirf dukan", "sirf dukaan", "dukan par", "in-store only", "صرف دکان")) return "counter";
        return null;
    }

    private Task AskSalesModeAsync(Seller seller, CancellationToken ct)
    {
        _lastReply = MessageTemplates.Get("sales-mode.001");
        return _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, _lastReply,
            new[] { MessageTemplates.Get("sales-mode.counter.label"), MessageTemplates.Get("sales-mode.delivery.label") }, ct);
    }

    /// <summary>
    /// Ends setup: the free trial starts and the seller is idle. The last question ("do you ship too?", which decides whether orders ask for a phone
    /// and address) comes before the completion screen, which then waits for the next message. A command that ends setup passes
    /// <paramref name="askSalesMode"/> false: it runs now, so nothing is asked.
    /// </summary>
    private async Task CompleteSetupAsync(Seller seller, ConversationSession session, bool skipped, CancellationToken ct, string? shopType = null,
        bool askSalesMode = true)
    {
        seller.OnboardingComplete = true;
        StartTrial(seller);
        SetState(session, ConversationState.Idle);
        if (askSalesMode && seller.SalesMode is null && _turnCtx is not null)
        {
            _turnCtx.PendingSetupDone = new PendingSetupDoneData(skipped, shopType);
            _turnCtx.AwaitingSalesMode = true;
            _turnCtx.SalesModeJustAsked = true;
            await AskSalesModeAsync(seller, ct);
            return;
        }
        await SendSetupDoneAsync(seller, skipped, shopType, ct);
    }

    private async Task SendPendingSetupDoneAsync(Seller seller, SessionContextData ctx, CancellationToken ct)
    {
        if (ctx.PendingSetupDone is not { } done) return;
        ctx.PendingSetupDone = null;
        await SendSetupDoneAsync(seller, done.Skipped, done.ShopType, ct);
    }

    private async Task SendSetupDoneAsync(Seller seller, bool skipped, string? shopType, CancellationToken ct)
    {
        // One template per paragraph, so each is translated by its hand-written text.
        var paragraphs = new List<string> { MessageTemplates.Get("onboarding.done") };
        // Picking the kind of shop ends setup: say which one was set, so a tap or a spoken number visibly "took".
        if (shopType is not null)
            paragraphs.AddRange(new[] { MessageTemplates.Get("onboarding.039", shopType), MessageTemplates.Get("onboarding.next") });
        else
            paragraphs.Add(MessageTemplates.Get(skipped ? "onboarding.024" : "onboarding.025"));
        if (TrialStartedText(seller).Trim() is { Length: > 0 } trial) paragraphs.Add(trial);
        paragraphs.Add(MessageTemplates.Get("disclaimer.001"));
        paragraphs.Add(MessageTemplates.Get("onboarding.013"));
        // One list with the next steps (the 2-minute guide is a row in it).
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, string.Join("\n\n", paragraphs),
            MessageTemplates.Get("onboarding.options"), AfterSetupSections(), ct);
    }

    private static readonly string BusinessInfoPrompt =
        MessageTemplates.Get("onboarding.022");

    /// <summary>"Lahore, Clothing, @ayesha.collections" — the @handle can be anywhere; the rest is city then business type.</summary>
    // Words and numbers a product, a price or an order has and a city name never does.
    private static readonly Regex GoodsNotCity = new(
        @"\p{Nd}|(?<!\p{L})(?:add|at|rs|pkr|rupees?|rupay|rupaye|price|stock|cost|qty|quantity|kg|kilo|gram|ltr|liter|litre|l|ml|dozen|order)(?!\p{L})|[=+]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>True when the answer to "which city?" is really products, prices or an order. An Instagram handle (it may have digits) is not looked at.</summary>
    internal static bool LooksLikeGoodsNotCity(string text) => GoodsNotCity.IsMatch(InstagramHandle.Replace(text, " "));

    private static void ApplyBusinessInfo(Seller seller, string message, bool keepType = false)
    {
        var handle = InstagramHandle.Match(message);
        if (handle.Success) seller.InstagramHandle = handle.Value;
        var parts = InstagramHandle.Replace(message, "")
            .Split(new[] { ',', '\n', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.Length > 0).ToList();
        if (parts.Count > 0) seller.City = parts[0];
        if (parts.Count > 1 && !keepType) seller.BusinessType = parts[1];
    }

    /// <summary>
    /// After the shop city and type: straight to the first product. The "how many products" question is not asked in the MVP;
    /// the product examples come from the seller's kind of shop.
    /// </summary>
    private async Task StartProductStepAsync(Seller seller, ConversationSession session, CancellationToken ct)
    {
        SetState(session, ConversationState.OnboardingAddProduct);
        await ReplyAsync(seller, MessageTemplates.Get("onboarding.010", BusinessInfoSummary(seller), MessageTemplates.Get("onboarding.021", MessageTemplates.Get("product.formats", ProductFormatArgs(Industry(seller))))), ct);
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("onboarding.012"),
            "Options dekhein", CatalogStepQuickActionsFor(), ct);
    }

    private static string BusinessInfoSummary(Seller seller) =>
        string.Join(", ", new[] { seller.City, seller.BusinessType is null ? null : MessageTemplates.Get("onboarding.business", seller.BusinessType), seller.InstagramHandle }
            .Where(v => !string.IsNullOrWhiteSpace(v)));

    private async Task HandleBusinessInfoAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        SetState(session, ConversationState.Idle);
        if (CancelWords.Contains(message.Trim()))
        {
            await ReplyAsync(seller, MessageTemplates.Get("onboarding.003"), ct);
            return;
        }
        if (CommandParser.TryParse(message) is { } command)
        {
            await ExecuteCommandAsync(seller, session, ctx, command, ct);
            return;
        }

        // The first part is the city: product text is never saved there; the question stays open.
        if (LooksLikeGoodsNotCity(InstagramHandle.Replace(message, "").Split(new[] { ',', '\n', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? ""))
        {
            SetState(session, ConversationState.AwaitingBusinessInfo);
            await ReplyAsync(seller, MessageTemplates.Get("onboarding.city.invalid"), ct);
            return;
        }

        ApplyBusinessInfo(seller, message);
        await ReplyAsync(seller, MessageTemplates.Get("onboarding.004", BusinessInfoSummary(seller), (IndustryProfiles.Resolve(seller.BusinessType) != IndustryProfiles.General ? "\n💡 Is qism ki dukaan ke examples aur tips ke liye \"industry\" likhein." : "")), ct);
    }
    private static readonly Regex DoneOrSkip = new(@"^(done|skip)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // "ok", "theek hai", "shukriya": a reply to the last message, not a product or an order.
    private static readonly HashSet<string> AcknowledgementWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ok", "okay", "k", "theek", "theek hai", "thik", "thik hai", "ji", "jee", "acha", "achha", "shukriya", "shukria", "thanks", "thank you"
    };
    private static readonly string[] AddProductChoices = { "➕ Aur product", "📋 Catalog dekhein", "✅ Done" };

    // Row ids are real commands — a tapped row arrives as that text.
    private IReadOnlyList<Abstractions.MenuSection> AfterSetupSections()
    {
        static Abstractions.MenuRow Row(string command, string key) => new(command, MessageTemplates.Get(key));
        return new[]
        {
            new Abstractions.MenuSection(MessageTemplates.Get("onboarding.section"), VisibleRows(new[]
            {
                // Products first: the tap-by-tap order picks from the catalog.
                Row("add product", "onboarding.row.product"),
                // "new order" opens the tap-by-tap order (customer, then product), which needs no typing.
                Row("new order", "onboarding.row.order"),
                Row("guide", "onboarding.row.guide"),
                Row("catalog", "onboarding.row.catalog"),
                Row("add payment", "onboarding.row.payment"),
                Row("menu", "onboarding.row.menu"),
                Row("help", "onboarding.row.help")
            }))
        };
    }

    // Offered right after the catalog-size question, alongside the "enter your first product" prompt — a way
    // out for sellers who aren't ready to type products yet. 4 options need a list (WhatsApp buttons cap at 3).
    // Row ids are real commands, all recognized as escape hatches by the OnboardingAddProduct handler below.
    private static readonly IReadOnlyList<Abstractions.MenuSection> CatalogStepQuickActions = new[]
    {
        new Abstractions.MenuSection("Ya, kuch aur karein", new[]
        {
            new Abstractions.MenuRow("add product", "➕ Product add karein"),
            new Abstractions.MenuRow("setup", "⚙️ Setup"),
            new Abstractions.MenuRow("new order", "📦 New Order"),
            new Abstractions.MenuRow("guide", "📖 Guide"),
            new Abstractions.MenuRow("connect instagram", "📷 Instagram Connect")
        })
    };

    /// <summary>The "connect instagram" row is left out while Features:Instagram is off.</summary>
    private IReadOnlyList<Abstractions.MenuSection> CatalogStepQuickActionsFor() => _features.Instagram
        ? CatalogStepQuickActions
        : CatalogStepQuickActions
            .Select(s => new Abstractions.MenuSection(s.Title, s.Rows.Where(r => r.Id != "connect instagram").ToArray()))
            .ToArray();

    /// <summary>After each product: the confirmation and the next-step buttons in one message, so the options sit right under it.</summary>
    private Task SendAddProductChoicesAsync(Seller seller, string text, CancellationToken ct) =>
        _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get("onboarding.005", text), AddProductChoices, ct);

    /// <summary>A tapped button's label without emoji/punctuation, lower-cased ("✅ Done" -> "done").</summary>
    private static string ButtonWords(string message) =>
        Regex.Replace(message, @"[^\p{L}\p{N} ]", "").Trim().ToLowerInvariant();
    private static readonly string[] ManyProductsWords =
        { "zyada", "ziyada", "bohat", "bohot", "bahut", "kafi", "many", "more", "a lot", "lots", "bara", "bara (20+)", "20+" };

    /// <summary>
    /// The step after the shop name: the city (optional), then the kind of shop as taps; the Instagram handle is not asked in the MVP.
    /// Skip is a tap, not a word to type. A real order sent at any step also ends setup (TryOrderDuringOnboardingAsync), and the seller is told so.
    /// </summary>
    private Task AskCityAsync(Seller seller, ConversationSession session, CancellationToken ct)
    {
        SetState(session, ConversationState.OnboardingOptionalDetails);
        return _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("onboarding.006"), new[] { "Skip" }, ct);
    }

    // The Sellers.BusinessName column length (AppDbContext).
    private static string FitShopName(string name) => name.Length <= 200 ? name : name[..200].TrimEnd();

    private async Task HandleOnboardingAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        // "meri dukaan ka naam hai X" is a name, not an answer: a correction after the name is set keeps the question open.
        if (session.State is ConversationState.OnboardingIndustry or ConversationState.OnboardingOptionalDetails
            && CommandParser.TryParseShopName(message, out var renamed))
        {
            seller.BusinessName = FitShopName(renamed);
            await ReplyAsync(seller, MessageTemplates.Get("onboarding.200", seller.BusinessName), ct);
            if (session.State == ConversationState.OnboardingIndustry) await AskIndustryAsync(seller, null, ct);
            return;
        }

        // "customer add Sara, Model Town" / "naya client Sara address ...": a buyer saved at any setup step, by plain rules (no AI). At the shop-name
        // step a bare "New Customer Care" is a shop name, so a customer there needs a phone, address or city too.
        if (session.State is ConversationState.OnboardingBusinessName or ConversationState.OnboardingIndustry or ConversationState.OnboardingOptionalDetails
                or ConversationState.OnboardingCatalogSize or ConversationState.OnboardingAddProduct
            && CommandParser.TryParse(message) is { Kind: CommandKind.CustomerAdd } add
            && (session.State != ConversationState.OnboardingBusinessName || add.Text2 is not null || add.Text3 is not null || add.Text4 is not null))
        {
            var saved = await SaveNewCustomerAsync(seller, new AiNewCustomer { Name = add.Text!, Phone = add.Text2, Address = add.Text3, City = add.Text4 }, ct);
            if (await EndSetupAfterCustomerAsync(seller, session, saved, ct)) return;
            await RepromptOnboardingStepAsync(seller, session, saved, ct);
            return;
        }

        switch (session.State)
        {
            case ConversationState.OnboardingBusinessName:
                if (await TryOnboardingShortcutAsync(seller, session, ctx, message, ct)) return;
                // A product line is not a shop name: it is saved and the name is asked again, instead of saving "Frock - 1800" as the shop.
                if (await TrySaveProductDuringOnboardingAsync(seller, session, ctx, message, ct)) return;
                if (await TryOrderDuringOnboardingAsync(seller, session, ctx, message, requirePhoneHint: true, ct)) return;
                seller.BusinessName = FitShopName(CommandParser.TryParseShopName(message, out var typedName) ? typedName : message);
                await AskCityAsync(seller, session, ct);
                return;

            case ConversationState.OnboardingIndustry:
            {
                if (CommandParser.TryParse(message) is { Kind: CommandKind.Help or CommandKind.Menu } helpCmd)
                {
                    await ExecuteCommandAsync(seller, session, ctx, helpCmd, ct);
                    return;
                }
                // "skip" / "done" end setup without a kind of shop (settable later with "industry"); "cancel" / "no" or a greeting just shows the list again.
                if (DoneOrSkip.IsMatch(message.Trim()))
                {
                    await CompleteSetupAsync(seller, session, skipped: true, ct);
                    return;
                }
                if (CancelWords.Contains(message.Trim()) || CommandParser.TryParse(message) is { Kind: CommandKind.Greeting })
                {
                    await AskIndustryAsync(seller, null, ct);
                    return;
                }
                // A start-step button tapped here (e.g. "Purana data") is not an unknown shop type: answer it instead of apologising.
                if (ButtonLikeOnboardingWords.Contains(ButtonWords(message)) || IsLanguageButton(message))
                {
                    if (ButtonWords(message) is "purana data" or "puraana data")
                        await HandleImportHelpAsync(seller, ct);
                    else
                        await AskIndustryAsync(seller, null, ct);
                    return;
                }
                var picked = PickIndustry(message);
                if (picked is null && await TrySaveProductDuringOnboardingAsync(seller, session, ctx, message, ct)) return;
                if ((picked is null || PhoneNumber.IsMatch(message))
                    && await TryOrderDuringOnboardingAsync(seller, session, ctx, message, requirePhoneHint: true, ct)) return;
                // "joote bechta hoon" matches no alias: the AI reads which kind of shop it is, quoting the words (flag DynamicAnswers); the aliases stay the free first check.
                if (picked is null)
                {
                    var shops = IndustryProfiles.All.Append(IndustryProfiles.General).ToList();
                    if (await TryReadChoiceAsync(DescribeVoiceSituation(seller, ctx), shops.Select(p => p.Title).ToList(), message, ct) is { } shopNumber)
                        picked = shops[shopNumber - 1];
                }
                if (picked is null)
                {
                    // A real command here (e.g. "orders today") runs only after setup: say so, then show the list again.
                    if (CommandParser.TryParse(message) is { Kind: not (CommandKind.Help or CommandKind.Menu) })
                    {
                        await ReplyAsync(seller, MessageTemplates.Get("onboarding.036"), ct);
                        await AskIndustryAsync(seller, null, ct);
                        return;
                    }
                    await AskIndustryAsync(seller, message.Trim(), ct);
                    return;
                }
                seller.BusinessType = picked.Title;
                await _db.SaveChangesAsync(ct);
                // Setup needs only the shop name and the kind of shop; the rest (city, products, customers) is added later.
                await CompleteSetupAsync(seller, session, skipped: true, ct, picked.Title);
                return;
            }

            case ConversationState.OnboardingOptionalDetails:
                if (CommandParser.TryParse(message) is { Kind: not CommandKind.AddProduct } parsedOptional)
                {
                    if (parsedOptional.Kind is CommandKind.Help or CommandKind.Menu or CommandKind.ConnectInstagram)
                    {
                        await ExecuteCommandAsync(seller, session, ctx, parsedOptional, ct);
                        return;
                    }

                    await ReplyAsync(seller, MessageTemplates.Get("onboarding.008"), ct);
                    return;
                }
                // A product line is not the city or Instagram handle: it is saved and this step stays open.
                if (await TrySaveProductDuringOnboardingAsync(seller, session, ctx, message, ct)) return;
                if (await TryOrderDuringOnboardingAsync(seller, session, ctx, message, requirePhoneHint: true, ct)) return;
                // "Add Sugar 5kg at 900 and Pepsi 1.5L at 220" is products or an order, never a city: nothing is saved and the city is asked again.
                if (!DoneOrSkip.IsMatch(message) && LooksLikeGoodsNotCity(message))
                {
                    await ReplyAsync(seller, MessageTemplates.Get("onboarding.city.invalid"), ct);
                    return;
                }
                // The city was the answer here; the kind of shop comes next as taps, then the first product (no product-count question).
                if (!DoneOrSkip.IsMatch(message)) ApplyBusinessInfo(seller, message, keepType: true);
                if (_features.IndustryQuestion)
                {
                    SetState(session, ConversationState.OnboardingIndustry);
                    await AskIndustryAsync(seller, null, ct);
                    return;
                }
                await StartProductStepAsync(seller, session, ct);
                return;

            case ConversationState.OnboardingCatalogSize:
                if (await TryOrderDuringOnboardingAsync(seller, session, ctx, message, requirePhoneHint: true, ct)) return;
                SetState(session, ConversationState.OnboardingAddProduct);
                var many = ManyProductsWords.Any(w => message.Contains(w, StringComparison.OrdinalIgnoreCase))
                           || message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(w => int.TryParse(w, out var n) && n > 20);
                await ReplyAsync(seller, many
                    ? MessageTemplates.Get("onboarding.020", string.Join("\n", Industry(seller).ProductLines))
                    : MessageTemplates.Get("onboarding.021", Industry(seller).SimpleProduct), ct);
                await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("onboarding.012"),
                    "Options dekhein", CatalogStepQuickActionsFor(), ct);
                return;

            case ConversationState.OnboardingAddProduct:
                if (await TryHandlePriceWaitReplyAsync(seller, ctx, message, ct)) return;
                if (DoneOrSkip.IsMatch(message) || ButtonWords(message) == "done")
                {
                    await CompleteSetupAsync(seller, session, skipped: message.Equals("skip", StringComparison.OrdinalIgnoreCase), ct);
                    return;
                }

                var choice = ButtonWords(message);
                if (choice is "add another" or "aur product" or "add more" or "aur")
                {
                    await ReplyAsync(seller, MessageTemplates.Get("onboarding.015", Industry(seller).SimpleProduct), ct);
                    return;
                }

                if (choice is "catalog dekhein" or "catalog")
                {
                    var catalog = await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive).OrderBy(p => p.Id).ToListAsync(ct);
                    var list = catalog.Count == 0
                        ? MessageTemplates.Get("onboarding.026")
                        : MessageTemplates.Get("onboarding.027", catalog.Count, string.Join("\n", catalog.Select((p, i) => $"{i + 1}. {Formatters.ProductLabel(p)} - {Formatters.Money(p.Price)}")));
                    await SendAddProductChoicesAsync(seller, list, ct);
                    return;
                }

                var productLines = message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .SelectMany(ExpandProductLine)
                    .ToList();
                if (productLines.Count > 0 && productLines.All(p => p is not null))
                {
                    // One product line is shown back for YES first (saved by TryHandlePendingProductAsync).
                    if (_features.ProductConfirmation && productLines.Count == 1)
                    {
                        await AskProductConfirmationAsync(seller, ctx, new[] { productLines[0]! }, ct);
                        return;
                    }
                    var added = new List<Product>();
                    foreach (var line in productLines)
                        if ((await UpsertProductAsync(seller, line!, ct)).Product is { } listed) added.Add(listed);
                    await _db.SaveChangesAsync(ct);
                    var total = await _db.Products.CountAsync(p => p.SellerId == seller.Id && p.IsActive, ct);
                    var summary = added.Count == 1
                        ? MessageTemplates.Get("onboarding.028", Formatters.ProductLabel(added[0]), Formatters.Money(added[0].Price), ProductDetailsText(added[0]))
                        : MessageTemplates.Get("onboarding.029", added.Count, string.Join("\n", added.Select(p => $"• {Formatters.ProductLabel(p)} - {Formatters.Money(p.Price)}{ProductDetailsText(p)}")));
                    await SendAddProductChoicesAsync(seller, $"{summary}\n\nCatalog mein ab {total} product{(total == 1 ? "" : "s")} hain.", ct);
                    return;
                }

                // Mid-onboarding interruption (spec screen 17): a recognised command doesn't
                // execute yet — the catalog step must finish (or be explicitly skipped) first.
                // Escape-hatch commands (help/menu/connect instagram/setup/new order/guide) still
                // work since they can't corrupt onboarding state and the seller needs a way out
                // if stuck — Guide is state-preserving too (see StartGuideAsync/ExitGuide).
                if (CommandParser.TryParse(message) is { } parsed)
                {
                    if (parsed.Kind is CommandKind.Help or CommandKind.Menu or CommandKind.ConnectInstagram or CommandKind.ImportCatalogSheet
                        or CommandKind.BusinessSetup or CommandKind.NewOrderHelp or CommandKind.Guide or CommandKind.Stock
                        or CommandKind.ImportHelp or CommandKind.ImportTemplate or CommandKind.HowTo or CommandKind.CommandList
                        or CommandKind.CustomerSearch or CommandKind.OrderSearch or CommandKind.CustomerOrderLookup
                        // Read-only lookups: they change nothing, so the seller can check orders or reports during setup.
                        or CommandKind.OrdersToday or CommandKind.OrderPage or CommandKind.PendingOrders or CommandKind.UnpaidOrders
                        or CommandKind.TodaysSummary or CommandKind.Profit or CommandKind.Margin or CommandKind.WeeklySummary
                        or CommandKind.CustomerList or CommandKind.MenuCategory or CommandKind.Insight)
                    {
                        await ExecuteCommandAsync(seller, session, ctx, parsed, ct);
                        return;
                    }

                    // A product is already saved, so the catalog step is finished: a real command is the seller moving on. Setup ends here
                    // (nobody has to type "done") and the command runs. With an empty catalog it still waits, "skip" being the way out.
                    if (await _db.Products.AnyAsync(p => p.SellerId == seller.Id && p.IsActive, ct))
                    {
                        await CompleteSetupAsync(seller, session, skipped: false, ct, askSalesMode: false);
                        await ExecuteCommandAsync(seller, session, ctx, parsed, ct);
                        return;
                    }

                    await ReplyAsync(seller,
                        MessageTemplates.Get("onboarding.016"), ct);
                    return;
                }

                // Not a product line or command: if it's really a customer order (it names a buyer phone), take it instead of rejecting it.
                // Without a phone, free text here is the seller describing their own stock ("mere paas 4 lawn suit hain, 3500"), never an order.
                var probe = new OnboardingProbe();
                if (await TryOrderDuringOnboardingAsync(seller, session, ctx, message, requirePhoneHint: true, ct, probe)) return;

                if (AcknowledgementWords.Contains(ButtonWords(message)))
                {
                    await ReplyAsync(seller, MessageTemplates.Get("onboarding.017", Industry(seller).SimpleProduct), ct);
                    return;
                }

                // "teen chadar aur do stole naye products hain": the seller is naming products (maybe without prices) — read it and ask for the prices.
                var stockAnalysis = IsTapped(message) ? new AiMessageAnalysis { Intent = "unclear" } : probe.Analysis ?? await _ai.AnalyzeMessageAsync(AiContext(seller, await LoadCatalogAsync(seller, ct), ctx), message, ct);
                // "naya client Muhammad Ali, address Model Town Lahore": a buyer to save before any order (no items, so not an order).
                if (stockAnalysis is { Intent: "add_customer", NewCustomer: { } buyer })
                {
                    var savedBuyer = await SaveNewCustomerAsync(seller, buyer, ct);
                    if (await EndSetupAfterCustomerAsync(seller, session, savedBuyer, ct)) return;
                    await SendAddProductChoicesAsync(seller, savedBuyer, ct);
                    return;
                }

                if (stockAnalysis is { Intent: "add_products", NewProducts.Count: > 0 })
                {
                    await HandleNewProductsAsync(seller, ctx, stockAnalysis.NewProducts, message, ct);
                    return;
                }

                // "Handbag - abc" / "Scarf -": it is clearly a product line, so say which part could not be read instead of a generic failure.
                if (BrokenPriceLine.Match(message.Trim()) is { Success: true } broken && !PhoneNumber.IsMatch(message) && broken.Groups["name"].Value.Trim().Split(' ').Length <= 4)
                {
                    var productName = broken.Groups["name"].Value.Trim();
                    var wrote = broken.Groups["v"].Value.Trim();
                    await ReplyAsync(seller,
                        MessageTemplates.Get("onboarding.018", productName, (wrote.Length == 0 ? " (price likhi nahi)" : $" (\"{wrote}\")"), productName), ct);
                    return;
                }

                await ReplyAsync(seller,
                    MessageTemplates.Get("onboarding.019", Industry(seller).SimpleProduct), ct);
                return;

            case ConversationState.OnboardingLanguage:
                await OnboardingLanguageChosenAsync(seller, session, ctx, message, ct);
                return;

            case ConversationState.OnboardingStartChoice:
                await HandleOnboardingStartChoiceAsync(seller, session, ctx, message, ct);
                return;

            default:
                // First touch from a brand-new seller (any message): intro + language picker.
                await StartOnboardingAsync(seller, session, ct);
                return;
        }
    }

    // Shown before the seller has chosen a language, so it's always in Urdu script regardless of their eventual preference.
    private static readonly string IntroText =
        MessageTemplates.Get("onboarding.030");

    private static readonly string LanguagePromptText = MessageTemplates.Get("onboarding.031");

    private async Task StartOnboardingAsync(Seller seller, ConversationSession session, CancellationToken ct)
    {
        SetState(session, ConversationState.OnboardingLanguage);
        await ReplyAsync(seller, IntroText, ct);
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, LanguagePromptText, Lang.ButtonLabels, ct);
    }
}

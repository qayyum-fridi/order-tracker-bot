using OrderTrackerBot.Application.Conversation;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Intents;

namespace OrderTrackerBot.Infrastructure.Ai;

/// <summary>
/// Talks to the OpenAI Chat Completions API using a strict JSON-schema response so the
/// single free-form call (order extraction + intent classification + clarification) always
/// comes back as parseable structured data instead of prose. Screenshots go through the same
/// call with the image attached (vision input).
/// </summary>
public class OpenAiOrderAssistant : IAiOrderAssistant
{
    private readonly HttpClient _httpClient;
    private readonly OpenAiOptions _options;
    private readonly ILogger<OpenAiOrderAssistant> _logger;
    private readonly IIssueReporter _issues;

    public OpenAiOrderAssistant(HttpClient httpClient, IOptions<OpenAiOptions> options, ILogger<OpenAiOrderAssistant> logger, IIssueReporter issues)
    {
        _issues = issues;
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public Task<AiMessageAnalysis> AnalyzeMessageAsync(AiAnalysisContext context, string message, CancellationToken cancellationToken = default) =>
        AnalyzeAsync(context, message, cancellationToken);

    public Task<AiMessageAnalysis> AnalyzeImageAsync(AiAnalysisContext context, AiImageInput image, CancellationToken cancellationToken = default)
    {
        using var picture = ConversationTrace.TagAiKind("analyze");
        var dataUrl = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Bytes)}";
        var content = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = "The seller forwarded this screenshot. It is either a customer's order (Instagram/TikTok/WhatsApp/Facebook " +
                           "DM or comment) or a payment receipt (JazzCash/Easypaisa/bank transfer). It may instead be a handwritten or printed shop ledger, " +
                           "cash book or daily accounts page (روزنامچہ / کھاتہ / تفصیل آمدن / تفصیل خرچ: a multi-row tabular or ruled page with 4 or more separate line-item entries and amounts): " +
                           "then set looks_like_ledger=true, intent=unclear, is_order_attempt=false and leave orders empty; never turn its rows into an order or invent a customer." +
                           " A handwritten or printed order slip or notebook page (Urdu script / Nastaliq, Roman Urdu or English) with a name, phone or address next to items to buy " +
                           "is a customer order even with no heading such as Order or Invoice; several customers on one page are several orders." +
                           (string.IsNullOrWhiteSpace(image.Caption) ? "" : $" Seller's caption: {image.Caption}")
            },
            new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = dataUrl } }
        };
        return AnalyzeAsync(context, content, cancellationToken);
    }

    private async Task<AiMessageAnalysis> AnalyzeAsync(AiAnalysisContext context, JsonNode userContent, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            _logger.LogWarning("OpenAI API key not configured — treating message as unclear.");
            return new AiMessageAnalysis
            {
                Intent = "unclear",
                IsOrderAttempt = false,
                AiUnavailable = true,
                ClarificationQuestion = "Maaf kijiye, mujhe aapki baat samajh nahi aayi 🙏 Kya aap yeh kehna chahte hain:",
                ClarificationOptions = { "Naya order add karna chahte hain", "Kisi order ka status update karna chahte hain" }
            };
        }

        var catalogText = context.Catalog.Count == 0
            ? "(catalog is empty)"
            : string.Join("\n", context.Catalog.Select(c => $"- {c.Name}: Rs.{c.Price}"));

        var systemPrompt =
            "You are the order-parsing engine behind a WhatsApp bot used by a small business seller (named at the end). " +
            "The seller (never the end customer) sends you freeform messages or screenshots in Roman Urdu, Urdu script, and/or English, often mixed. " +
            "Classify the intent and, for orders, extract structured fields. Never invent data that is not in the message. Match product names loosely " +
            "(typos, informal names, missing words) against this seller's catalog (listed at the end). " +
            "intent values: new_order (a customer order to record), status_update (an order was shipped/delivered etc.), customer_feedback " +
            "(the seller relays how a buyer felt about their order, e.g. \"ayesha bahut khush thi order se\" — fill feedback), off_topic (small talk " +
            "or chatter unrelated to the business, e.g. \"bohat thak gayi hoon aaj\"), support_query (the seller forwards a question a buyer " +
            "asked them, e.g. \"mera order kab tak aayega? — Bilal ne poocha\" or \"Ayesha pooch rahi hai Karachi bhejte hain?\" — fill support_query " +
            "with the buyer's name and the question itself; use support_query ONLY when a buyer is named as the one asking. A question the seller " +
            "asks about their own records (\"mere paas orders kitne hain\", \"kitne customers hain\", \"stock kaisa hai\") is NOT support_query: " +
            "use the intent that answers it or unclear), add_products (the seller is telling you which products THEY sell or stock — " +
            "\"mere paas 3 khaddar chadar aur 2 wool [[sample2]] hain\", \"yeh naye products hain\" — with no customer buying anything: this is NOT an order; " +
            "set is_order_attempt=false and list each product in new_products with its price in rupees when the seller said one, else null; the name " +
            "is the product only, without a unit or quantity word such as thaan/gaz/kg. Also fill cost_price (what it cost the seller to buy, \"kharid/cost\"), " +
            "stock_qty (how many they have) and attributes (other facts, each as name+value, e.g. colour, size, fabric) ONLY when the seller said them, else null / an empty list; " +
            "If the seller gives a price RANGE (\"X se Y tak\", \"between X and Y\") fill price_low and price_high and leave price null. If the seller names several colours or " +
            "sizes of the SAME product (variants), list them in colors / sizes, one entry each, instead of making several products. Voice notes are speech-to-text and contain " +
            "mistakes and filler words: write spoken numbers as digits, ignore filler, and never turn a word you cannot read into a number; copy product names, colours and sizes " +
            "as the seller said them, in their own script. For every number you fill (price, cost_price, stock_qty, price_low, price_high) also copy into price_words, " +
            "cost_words, stock_words, price_low_words, price_high_words the exact words from the seller's message that state that number, spelled and written exactly as in the " +
            "message (a misspelt or odd word included), else null; never write words that are not in the message; " +
            "a number is never copied from the catalog), add_customer (the seller is saving a new buyer before any order, e.g. \"naya client hai Muhammad Ali, address Model Town Lahore, phone baad mein\": no items and no price, so set is_order_attempt=false and fill new_customer with name, phone (digits only, else null), address and city, null when not said), create_discount (the seller wants to make/add a discount code or offer, in any wording or just " +
            "describing it — \"naya discount banain\", \"ye ek naya discount hai jo product ke liye hoga\": not an order, not off_topic; set is_order_attempt=false), unclear. " +
            "For new_order put one entry per customer in orders (two different customers in one message = two entries). Quantity is the number " +
            "of catalog units; for weight-sold items like \"15kg kaju\" use the number of kg (15). " +
            "A customer's name can be followed by a quantity and an item: in \"Ayesha 2 suit, 03001234567, advance 500\" customer_name is Ayesha, " +
            "the item is \"suit\" with quantity 2, phone is 03001234567 and advance is 500. The customer name is never part of the product name. " +
            "Fill an item's unit_price only when the seller wrote the price of ONE unit of that item (\"[[sample]] 3500\", \"[[sample]] 2 x 1800\"); a line total (\"2 [[sample]] 3600 total\"), " +
            "a delivery charge, an advance or a phone number is never a unit_price; null when no per-item price was written. " +
            "Required order fields are customer_name and phone; if either is missing, still return the order with what you found and list the " +
            "missing ones in missing_required_fields (values: 'CustomerName', 'Phone'). Address, payment_method, discount_code and order_source " +
            "(and delivery_charge: the delivery/shipping charge in rupees only when the order states one, e.g. \"delivery 250\", \"+200 delivery\"; " +
            "\"free delivery\" = 0; never fold it into an item price; null when not mentioned) " +
            "(instagram|whatsapp|tiktok|facebook|referral, only when evident) are optional. " +
            "Set is_ambiguous_item_grouping=true only when 2+ distinct items for ONE customer are named in a way that could mean either separate " +
            "orders or one combined order (e.g. \"2 suits, red and blue, for Ayesha\"). " +
            "ledger_rows is the number of separate line-item rows with an amount that you can see on such a page, and null when looks_like_ledger is false. " +
            "looks_like_ledger is true ONLY when the image clearly shows a multi-row tabular or ruled register, notebook page or expense list with 4 or more separate line-item rows and amounts (a handwritten roznamcha, a khata book, a multi-line expense list), with no buyers. " +
            "If the image shows a single physical product, medicine or cosmetic box, garment, packaged item or barcode without a multi-row ledger table, looks_like_ledger MUST be false; printed text, prices, codes or numbers on a product or its box are not ledger rows. A page listing one or more customers with the items each is buying is new_order (one entry in orders per customer), never a ledger, even with no heading; false for everything else. " +
            "If the input is a payment receipt, set intent=unclear, is_order_attempt=false and fill receipt (amount, provider, transaction id). " +
            "If the message is unclear, or could mean several different things the bot can do, set is_order_attempt=false and return a short Roman Urdu " +
            "clarification_question with 2-4 short clarification_options the seller can pick. Think of what the seller most plausibly wants: every different bot action " +
            "that fits their words is one option, written EXACTLY as the typed bot command (for example \"label 12\", \"business label\", \"receipt 12\", \"email receipt 12\", " +
            "\"printer\", \"drawer open\", \"cash in\", \"cash out\", \"scan\", \"barcode\", \"orders today\", \"catalog\", \"create discount\"; use a real order id from the latest orders when one is needed), " +
            "at most 20 characters each. Never guess one action when several fit: offer them all.";

        if (context.PendingPriceProducts.Count > 0)
            systemPrompt +=
                "\n\nPENDING PRICES: the bot just asked the seller for the price of these products: " + string.Join("; ", context.PendingPriceProducts) + ". " +
                "A message that gives a price for them is intent add_products and must list EXACTLY these product names (copy the spelling above) in new_products, " +
                "never a new product named after a unit or word in the message. One price for all (\"teenon ki 5000\", \"sab 5000\", \"har suit 5000\", \"5000 fi piece\") = " +
                "that price on every pending product; separate prices (\"chadar 800, [[sample2]] 1200\") = each price on its own product; a product with no price said stays price null. " +
                "Only treat the message as something else if it clearly is (an order, a command, a different product).";

        if (context.CancelUndoIntents)
            systemPrompt +=
                "\n\nCANCEL AND UNDO (Features:AiCancelUndo): intent cancel_order = the seller asks to cancel an existing order (\"order teen cancel kar do\", " +
                "\"Sara ka order cancel kar do\", \"order 1 cancel\"); intent undo = the seller asks to reverse the bot's LAST ACTION in this chat, with nothing else named " +
                "(\"undo\", \"wapas karo\", \"ulta kar do jo abhi kiya\"). Use undo ONLY for that. NOT undo: wapas or cancel about a stock number, a phone, an address, " +
                "a customer, an expense, a discount, an account or a reset (\"stock undo\", \"Sara ka phone wapas karo\", \"reset account ko cancel karo\", \"stock [[sample]] 0\"): " +
                "those are unclear or off_topic. Neither cancel_order nor undo is an order: set is_order_attempt=false and leave order null. " +
                "NUMBER WORDS: when the seller says an amount in words (Roman Urdu, Urdu script or English), write it as digits in the price, cost_price, " +
                "delivery_charge, advance and stock fields: \"do sau\" = 200, \"teen hazar do sau\" = 3200, \"ek hazar paanch sau\" = 1500, \"aath sau\" = 800, \"paanch hazar\" = 5000. " +
                "Only convert a number the seller clearly said; never guess one.";

        // The per-seller part goes last so OpenAI's prompt cache can reuse the long identical prefix across sellers and messages.
        systemPrompt += $"\n\nSeller business name: '{context.BusinessName}'. Shop kind: {SellerIndustry.Current.Title}. Units they sell in: {SellerIndustry.Current.Token("units")}.\nSeller catalog:\n" + catalogText;

        var requestBody = new JsonObject
        {
            ["model"] = _options.Model,
            ["temperature"] = 0.1,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = SellerIndustry.Fill(systemPrompt) },
                new JsonObject { ["role"] = "user", ["content"] = userContent }
            },
            ["response_format"] = BuildResponseFormat(context.CancelUndoIntents)
        };

        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var response = await SendWithRetryAsync("chat/completions", requestBody, cancellationToken);

            var payload = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellationToken);
            var content = payload?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            if (content is null) throw new InvalidOperationException("Empty OpenAI response");
            _logger.LogInformation("OpenAI order analysis took {Ms} ms", clock.ElapsedMilliseconds);

            return ParseAnalysis(content);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OpenAI order analysis failed — falling back to unclear.");
            await _issues.ReportAsync(IssueCodes.OpenAiAnalysisFailed, null, $"Seller: {context.BusinessName}", ex, cancellationToken);
            return new AiMessageAnalysis
            {
                Intent = "unclear",
                IsOrderAttempt = false,
                AiUnavailable = true,
                ClarificationQuestion = "⚠️ Maaf kijiye, is waqt aapki request poori nahi ho saki. Barae meherbani dobara koshish karein, ya tafseel se likhein.",
                ClarificationOptions = { "Naya order add karna chahte hain", "Kisi order ka status update karna chahte hain" }
            };
        }
    }

    public async Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
    {
        if (texts.Count == 0 || string.IsNullOrWhiteSpace(_options.ApiKey)) return null;
        try
        {
            var body = new JsonObject
            {
                ["model"] = _options.EmbeddingModel,
                ["input"] = new JsonArray(texts.Select(t => (JsonNode?)JsonValue.Create(t.Length > 500 ? t[..500] : t)).ToArray())
            };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var response = await SendWithRetryAsync("embeddings", body, cancellationToken);
            var payload = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellationToken);
            if (payload?["data"] is not JsonArray data || data.Count != texts.Count) return null;
            var vectors = data.Select(d => d?["embedding"] is JsonArray v ? v.Select(x => (float)(x?.GetValue<double>() ?? 0)).ToArray() : Array.Empty<float>()).ToList();
            _logger.LogInformation("OpenAI embeddings ({Count} texts) took {Ms} ms", texts.Count, clock.ElapsedMilliseconds);
            return vectors.Any(v => v.Length == 0) ? null : vectors;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "OpenAI embeddings failed — semantic match skipped.");
            return null;
        }
    }

    public async Task<bool?> ConfirmSamePhraseAsync(string taughtPhrase, string newPhrase, CancellationToken cancellationToken = default)
    {
        var json = await CompleteTextAsync(
            "Two messages sent to a WhatsApp shop-assistant bot by the same seller, in Roman Urdu, Urdu script or English (spelling and word forms vary: dikhao / dikha do, sale / sales, aaj / aj). " +
            "Do they ask for exactly the SAME thing (same request, same subject, same period)? Different subjects, customers, products, periods or amounts mean NO. " +
            "Return ONLY JSON {\"same\": true|false}. When unsure, answer false.",
            $"Taught message: {taughtPhrase}\nNew message: {newPhrase}", 0, "phrase similarity", cancellationToken, jsonMode: true);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("same", out var same)) return null;
            if (same.ValueKind == JsonValueKind.True) return true;
            if (same.ValueKind == JsonValueKind.False) return false;
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<bool?> ConfirmCommandMatchAsync(string message, string commandKind, CancellationToken cancellationToken = default)
    {
        var meaning = commandKind switch
        {
            "Insight" => "a business-analysis question about the shop's own data (averages, comparisons, stock, customers, returns, expenses…)",
            "FuzzyStatusUpdate" => "marking one existing order as shipped / delivered / paid / cancelled",
            "CustomerOrderLookup" => "showing the existing orders of one named customer",
            "ProductReport" => "a sales report for one named product",
            "CustomerSearch" => "finding a saved customer",
            "HowTo" => "asking how to do something with the bot",
            "Profit" => "showing the shop's profit for a period",
            "Margin" => "showing the profit margin of products",
            "CategorySales" => "showing sales per product category",
            "TodaysSummary" => "a sales summary for a day or a period",
            "TrendingProducts" => "showing the best-selling / trending products",
            "SlowMovers" => "showing the slow-moving products",
            "CustomerList" => "listing the saved customers",
            "CustomerDetail" => "showing the details of one named customer",
            "UnpaidOrders" => "listing the unpaid orders",
            "CodPending" => "listing the cash-on-delivery orders still pending",
            "PendingOrders" => "listing the pending orders",
            "ExpenseList" => "listing the recorded expenses",
            "LossList" => "listing the recorded losses",
            "WageList" => "listing the recorded wages",
            "EnquiryReport" => "a report of the buyers' enquiries per product",
            "MonthlyNet" => "the net result of the month (sales minus expenses)",
            "DiscountPerformance" => "how the discount codes performed",
            "LoyalCustomers" => "listing the loyal customers",
            "CustomerFeedbackList" => "listing the customer feedback",
            "DiscountList" => "listing the discounts",
            "TrackingLookup" => "looking up the tracking of an order",
            "OrderDetail" => "showing one order in full",
            "CatalogFilter" => "listing or filtering the catalog products",
            _ => commandKind
        };
        var json = await CompleteTextAsync(
            "A rule-based parser of a WhatsApp shop-assistant bot guessed that a seller's message means: " + meaning + ". The seller writes Roman Urdu, Urdu script or English. " +
            "Decide whether the message REALLY asks for that. It does NOT if it is a new order (customer, products, quantities, phone, address), a product/price list, a statement, small talk, or a different request. " +
            "Return ONLY JSON {\"fits\": true|false}. When unsure, answer true.",
            $"Message: {message}", 0, "rule match check", cancellationToken, jsonMode: true);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("fits", out var fits)) return null;
            if (fits.ValueKind == JsonValueKind.True) return true;
            if (fits.ValueKind == JsonValueKind.False) return false;
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<AiYesNoReading?> ReadYesNoWithQuoteAsync(string situation, string message, CancellationToken cancellationToken = default)
    {
        var json = await CompleteTextAsync(
            "A WhatsApp order-tracking bot for a small shop owner (the seller) asked the seller a yes / no question. The reply may be in Roman Urdu, Urdu script or English, in any wording or spelling. " +
            "Decide whether the reply says yes (agrees, approves, go ahead), no (refuses, does not want it), or other (anything else: a new request, a question, a different answer, unclear, hesitant). " +
            "Return ONLY JSON {\"answer\": \"yes\"|\"no\"|\"other\", \"quote\": \"<the exact words of the reply that say it, copied as written>\"}. " +
            "The quote must be copied from the reply; never write words that are not in it. If the reply asks for something else first, adds a condition, or is unsure, answer other.",
            $"Bot's question: {situation}\nSeller's reply: {message}", 0, "yes/no reading", cancellationToken, jsonMode: true);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var answer = doc.RootElement.TryGetProperty("answer", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            var quote = doc.RootElement.TryGetProperty("quote", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() : null;
            return answer is "yes" or "no" or "other" ? new AiYesNoReading { Answer = answer, Quote = quote?.Trim() ?? "" } : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<bool?> LooksLikeBusinessNameAsync(string message, CancellationToken cancellationToken = default)
    {
        var json = await CompleteTextAsync(
            "A WhatsApp order-tracking bot for small shops in Pakistan asked a new user to choose a setup option or write the name of their shop. The user typed one line, in Roman Urdu, Urdu script or English. " +
            "Decide whether the line is plausibly the NAME of a shop or business (for example \"Ali Clothing\", \"Bismillah General Store\", \"Sara Boutique\"), or something else: a greeting, " +
            "small talk, a question, a thanks, a command or any ordinary sentence (for example \"kya haal hai\", \"assalam o alaikum\", \"hello ji\", \"kaise ho\", \"mujhe madad chahiye\"). " +
            "Return ONLY JSON {\"is_name\": true|false}. When unsure, answer true.",
            $"Line: {message}", 0, "business name check", cancellationToken, jsonMode: true);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("is_name", out var v)) return null;
            return v.ValueKind == JsonValueKind.True ? true : v.ValueKind == JsonValueKind.False ? false : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<AiAmountReading?> ReadAmountWithQuoteAsync(string situation, string message, CancellationToken cancellationToken = default)
    {
        var json = await CompleteTextAsync(
            "A WhatsApp order-tracking bot for a small shop owner in Pakistan (the seller) asked for an amount of money or a count. The reply may be in Urdu script, Roman Urdu, English or a mix, " +
            "as digits or as spoken words, with filler around it (\"is ki qeemat\", \"rupay\", \"lagbhag\", \"approx\"). Work out the ONE amount it says, composing it from its parts. " +
            "Idioms: dedh/ڈیڑھ = 1.5x, dhai/dhaai/ڈھائی/اڑھائی = 2.5x, sawa/سوا = +0.25x, sadhe/saade/ساڑھے = +0.5x, paune/پونے = -0.25x of the unit that follows (sau = 100, hazar/ہزار = 1000, lakh = 100000); " +
            "e.g. sawa do hazar = 2250, paune teen hazar = 2750, saade teen sau = 350, dedh sau = 150. " +
            "Return ONLY JSON {\"amount\": <number or null>, \"quote\": \"<the exact words of the reply that say it, copied as written>\"}. " +
            "Use null when there is no amount, more than one, a taken-back one, or it is unclear. The quote must be copied from the reply; never write words that are not in it.",
            $"Bot's question: {situation}\nSeller's reply: {message}", 0, "amount reading", cancellationToken, jsonMode: true);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("amount", out var a) || a.ValueKind != JsonValueKind.Number || !a.TryGetDecimal(out var amount)) return null;
            var quote = doc.RootElement.TryGetProperty("quote", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() : null;
            return new AiAmountReading { Amount = amount, Quote = quote?.Trim() ?? "" };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<AiChoiceReading?> ReadChoiceWithQuoteAsync(string situation, IReadOnlyList<string> options, string message, CancellationToken cancellationToken = default)
    {
        if (options.Count == 0) return null;
        var list = string.Join("\n", options.Select((o, i) => $"{i + 1}) {o}"));
        var json = await CompleteTextAsync(
            "A WhatsApp order-tracking bot for a small shop owner (the seller) showed the seller a numbered list and the seller replied in words instead of a number. The reply may be in Roman Urdu, " +
            "Urdu script or English, in any wording or spelling. Decide which ONE option the reply means. " +
            "Return ONLY JSON {\"option\": <the option number, or 0>, \"quote\": \"<the exact words of the reply that point to it, copied as written>\"}. " +
            "Use 0 when the reply matches none of the options, matches more than one, is unclear, or is a different request (a new order, a command, a question). " +
            "The quote must be copied from the reply; never write words that are not in it.",
            $"What the bot asked: {situation}\nOptions:\n{list}\nSeller's reply: {message}", 0, "choice reading", cancellationToken, jsonMode: true);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var option = doc.RootElement.TryGetProperty("option", out var o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt32(out var n) ? n : -1;
            var quote = doc.RootElement.TryGetProperty("quote", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() : null;
            return option >= 0 && option <= options.Count ? new AiChoiceReading { Option = option, Quote = quote?.Trim() ?? "" } : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<string?> ClassifyMidFlowReplyAsync(string situation, string message, CancellationToken cancellationToken = default)
    {
        var json = await CompleteTextAsync(
            "A WhatsApp order-tracking bot for a small shop owner (the seller) just asked the seller a question. The seller's reply may be in Roman Urdu, Urdu script or English. " +
            "Decide what the reply is. Return ONLY JSON {\"route\": \"answer\"|\"new_order\"|\"cancel\"|\"skip\"|\"other\"}. " +
            "answer = it answers the bot's question (e.g. a phone number or a customer name when that is what was asked). " +
            "new_order = it is a new order or a list of items for some customer, not an answer to the question. " +
            "cancel = the seller wants to stop / drop / forget the order in progress (any wording, e.g. \"chhor do\", \"rehne do\", \"yeh nahi chahiye\", \"cancel kardein\"). " +
            "skip = the seller was asked for a phone number and says they do not have it now / will add it later (\"abhi number nahi hai, baad mein de dunga\"): the order should be saved without it. other = anything else (a different request or a question). When unsure between answer and another route, choose answer.",
            $"Bot's question / situation: {situation}\nSeller's reply: {message}", 0, "mid-flow reply routing", cancellationToken, jsonMode: true);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var route = doc.RootElement.TryGetProperty("route", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            return route is "answer" or "new_order" or "cancel" or "skip" or "other" ? route : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public Task<IntentRoute?> RouteIntentAsync(string message, IReadOnlyList<IntentDefinition> catalog, CancellationToken cancellationToken = default) =>
        RouteIntentCoreAsync(message, catalog, null, cancellationToken);

    public Task<IntentRoute?> RouteIntentWithContextAsync(string message, IReadOnlyList<IntentDefinition> catalog, AiRouteContext context, CancellationToken cancellationToken = default) =>
        RouteIntentCoreAsync(message, catalog, context, cancellationToken);

    private static string RouteUserText(string message, AiRouteContext? context)
    {
        if (context is null) return message;
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(context.ShopType)) lines.Add($"Kind of shop: {context.ShopType}");
        if (context.ProductNames.Count > 0) lines.Add($"Some of this shop's products: {string.Join(", ", context.ProductNames)}");
        if (!string.IsNullOrWhiteSpace(context.Situation)) lines.Add($"What the bot was doing with the seller: {context.Situation}");
        if (context.RecentMessages.Count > 0) lines.Add("The seller's last messages (oldest first): " + string.Join(" | ", context.RecentMessages));
        lines.Add($"Message to route: {message}");
        return string.Join("\n", lines);
    }

    private async Task<IntentRoute?> RouteIntentCoreAsync(string message, IReadOnlyList<IntentDefinition> catalog, AiRouteContext? context, CancellationToken cancellationToken)
    {
        if (catalog.Count == 0) return null;
        var menu = string.Join("\n", catalog.Select(i =>
            $"- {i.Id}: {i.Description} Examples: {string.Join(" | ", i.Examples)}. " +
            $"Slots: {string.Join(", ", i.Slots.Select(s => s.Name + (s.Required ? " (required)" : " (optional)")))}"));
        var json = await CompleteTextAsync(
            "You route a message from a small shop owner (Pakistan; Roman Urdu, Urdu script or English; spelling and word order vary) to ONE action from this list:\n" + menu + "\n" +
            "Return ONLY JSON {\"intent\": \"<id from the list, or none>\", \"slots\": {\"<slot name>\": \"<value>\"}, \"confidence\": <0 to 1>}. " +
            "Slot values are the seller's own words (a number as digits). Never invent a name, number or code that is not in the message; leave the slot out when it is not said. " +
            "Use none for a new order (customer plus items), a question about an existing order, small talk, or anything not in the list. When unsure, use none." +
            (context is null ? "" : " The lines before \"Message to route\" describe THIS seller's shop; use them only to understand what the message is about (which kind of work it belongs to, which product it may mean). " +
                "Never copy a name, number or code from them into a slot: slot values come only from the message itself."),
            RouteUserText(message, context), 0, "intent routing", cancellationToken, jsonMode: true);
        if (json is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("intent", out var intent) || intent.ValueKind != JsonValueKind.String) return null;
            var slots = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("slots", out var slotObject) && slotObject.ValueKind == JsonValueKind.Object)
                foreach (var slot in slotObject.EnumerateObject())
                    if (slot.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        slots[slot.Name] = slot.Value.ValueKind == JsonValueKind.String ? slot.Value.GetString() ?? "" : slot.Value.GetRawText();
            var confidence = root.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : 0;
            return new IntentRoute(intent.GetString() ?? "none", slots, confidence);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Most tokens a plan may use. With the schema every step also prints its null arguments (about 60 tokens), so 8 steps with items fit.</summary>
    private const int PlannerMaxTokens = 800;

    private static bool IsValidJson(string text)
    {
        try { using var _ = JsonDocument.Parse(text); return true; }
        catch (JsonException) { return false; }
    }

    public async Task<OrderTrackerBot.Application.Agent.AgentPlan?> PlanAsync(string message, string sellerContext,
        IReadOnlyList<OrderTrackerBot.Application.Agent.AgentTool> tools, CancellationToken cancellationToken = default)
    {
        var menu = string.Join("\n", tools.Select(t =>
            $"- {t.Name}: {t.Description} Args: {string.Join(", ", t.Args.Select(a => $"{a.Name} ({a.Kind}{(a.Required ? ", required" : "")})"))}" +
            (t.TakesItems ? ". Also items: [{\"product_id\": <id or omit>, \"name\": \"<as said>\", \"qty\": <n>}]" : "")));
        var system =
            "You plan the work for a small shop owner (Pakistan; Roman Urdu, Urdu script or English; spelling and word order vary) who talks to a WhatsApp order-tracking bot. " +
            "Decide what the bot should do for the message, using ONLY these tools:\n" + menu + "\n\n" +
            "The lines before \"Message\" are facts from the owner's own database. They are for understanding who or what is meant; they are NOT a to-do list: a product or customer being listed is never a reason to plan something for it.\n" +
            "Answer with ONLY this JSON shape: {\"steps\": [<step objects only>], \"question\": <string or null>, \"awaiting\": <null or {\"tool\": \"<tool>\", \"count\": <n>}>, \"confidence\": <0 to 1>, \"missing_for\": <the tool the question is for, or \"none\">}. " +
            "question, awaiting and confidence are top-level keys, never inside steps. A step is {\"tool\": \"<tool>\", \"args\": {...}} (plus \"items\" only for a tool that has items).\n\n" +
            "Rules:\n" +
            "1. Plan ONLY what the message asks, in the order it asks, each task once. Never add a step the owner did not ask for (no order after adding a product, no edits to other products). A phone number, address or other detail on its own is not an order.\n" +
            "2. add_product: only for a NEW product, with the price the owner said (if the owner corrects a number, \"100 nahi 120\", use the last one); several products with their prices in one message are one add_product each. edit_product: only when the owner asks to change the price, cost or stock of a LISTED product; give its product_id from the list and ONLY the argument that changes. " +
            "If the owner corrects themselves (\"500 nahi 650\"), use the final value. draft_order: only when the owner says who gets what.\n" +
            "3. Ids: put a product_id or customer_id ONLY when that exact number is listed in the facts, as a plain number. Otherwise leave the id out and give the name as said (customer_name, items.name); never invent an id and never put a name, text or # in an id.\n" +
            "4. Every args key is required by the schema: write null for each argument the owner did not say (never 0 or an empty string as a placeholder), and an empty items list for a tool without items. Numbers are digits, exactly as the owner said them; never calculate or guess one.\n" +
            "5. If something needed is missing (a price for a new product), if an edit names a product that is NOT in the facts, or if two listed people or products match equally, plan NO step for it and put ONE short question in question, in the owner's language (awaiting stays null). Never fill a missing price with 0. question is ONLY for asking the owner a missing detail of a task the tools can do. Never answer the owner's own questions, never state a price or any other fact, and never ask about something the tools cannot do (expenses, reports, cancelling): for those return the empty answer of rule 7.\n" +
            "5a. missing_for names the tool that the question is for. Use \"none\" when no tool needs anything from the owner: a question the owner asked you, an expense or money entry, a report, a payment, cancelling or deleting anything (the tools cannot do these), small talk. With \"none\", question must be null. A cancel or delete request has no steps and missing_for none.\n" +
            "5b. Names can be written in another script than the facts (Urdu script for a customer or product listed in Roman letters): match by sound and meaning and use the listed id; plan a new customer only when no listed person could be the one meant.\n" +
            "6. If the owner will give details one by one (\"3 products add karne hain, ek ek karke dunga\"), return no steps (awaiting is ONLY for this case, never together with steps), set awaiting to the tool and the count the owner said (in digits; if no number was said, 0 = until the owner says done), and put a short \"send the first one\" line in question.\n" +
            "7. confidence is how sure you are of this answer, including an answer that is only a question or an awaiting promise (0.8 or more when clear). Use 0 ONLY when none of the tools apply: then return {\"steps\": [], \"question\": null, \"awaiting\": null, \"confidence\": 0}. " +
            "Reports, small talk, cancelling or deleting anything, and questions about the business need none of the tools.\n" +
            "8. At most " + OrderTrackerBot.Application.Agent.AgentTools.MaxSteps + " steps.\n\n" +
            "Examples (different shop):\n" +
            "\"Scarf 450 add karo\" -> {\"steps\":[{\"tool\":\"add_product\",\"args\":{\"name\":\"Scarf\",\"price\":450}}],\"question\":null,\"awaiting\":null,\"confidence\":0.95}\n" +
            "\"Mug ka stock 30 kar do\" with \"#12 Mug\" in the facts -> {\"steps\":[{\"tool\":\"edit_product\",\"args\":{\"product_id\":12,\"stock\":30}}],\"question\":null,\"awaiting\":null,\"confidence\":0.95}\n" +
            "\"Rida ko 3 Mug bhej do\" with no Rida in the facts -> {\"steps\":[{\"tool\":\"draft_order\",\"args\":{\"customer_name\":\"Rida\"},\"items\":[{\"name\":\"Mug\",\"qty\":3}]}],\"question\":null,\"awaiting\":null,\"confidence\":0.9}\n" +
            "\"5 products add karne hain ek ek karke\" -> {\"steps\":[],\"question\":\"Pehla product likhein: Name - price\",\"awaiting\":{\"tool\":\"add_product\",\"count\":5},\"confidence\":0.9}\n" +
            "\"Scarf 450 aur Belt 300 dono add karo\" -> {\"steps\":[{\"tool\":\"add_product\",\"args\":{\"name\":\"Scarf\",\"price\":450}},{\"tool\":\"add_product\",\"args\":{\"name\":\"Belt\",\"price\":300}}],\"question\":null,\"awaiting\":null,\"confidence\":0.95}\n" +
            "\"Belt add karo\" (no price said) -> {\"steps\":[],\"question\":\"Belt ka price kya hai?\",\"awaiting\":null,\"confidence\":0.9}\n" +
            "\"Lamp ka price 90 kar do\" with no Lamp in the facts -> {\"steps\":[],\"question\":\"Lamp catalog mein nahi hai. Pehle add karein: Lamp - 90\",\"awaiting\":null,\"confidence\":0.9}\n" +
            "\"Lamp 90 add karo, uska phone 03001234567\" -> {\"steps\":[{\"tool\":\"add_product\",\"args\":{\"name\":\"Lamp\",\"price\":90}}],\"question\":null,\"awaiting\":null,\"confidence\":0.9}\n" +
            "\"Mug ka rate kya hai\" (a question about a price) -> {\"steps\":[],\"question\":null,\"awaiting\":null,\"confidence\":0}\n" +
            "\"kal 300 ka petrol dala\" (an expense) -> {\"steps\":[],\"question\":null,\"awaiting\":null,\"confidence\":0}\n" +
            "\"Mug ki cost 120 hai\" with \"#12 Mug\" in the facts -> {\"steps\":[{\"tool\":\"edit_product\",\"args\":{\"product_id\":12,\"cost\":120}}],\"question\":null,\"awaiting\":null,\"confidence\":0.95,\"missing_for\":\"none\"}\n" +
            "\"Sara ka order cancel kar do\" -> {\"steps\":[],\"question\":null,\"awaiting\":null,\"confidence\":0,\"missing_for\":\"none\"}\n" +
            "\"aaj ka mausam\" -> {\"steps\":[],\"question\":null,\"awaiting\":null,\"confidence\":0}";
        var user = $"{sellerContext}\nMessage: {message}";
        // Structured outputs: the answer must follow the schema, so the small model cannot derail (before this it sometimes broke the JSON after the first step and looped
        // "}  }  }" to the token limit: ~30 s, a proxy 502, or a 17-21 s retry on the stronger model). One more try on the stronger model if there is still no usable answer
        // (a refusal, an API error, a model that does not support the schema).
        var schema = (OrderTrackerBot.Application.Agent.AgentPlanSchema.Name, (JsonNode)OrderTrackerBot.Application.Agent.AgentPlanSchema.Build(OrderTrackerBot.Application.Agent.AgentTools.All));
        var json = await CompleteTextAsync(system, user, 0, "agent plan", cancellationToken, jsonMode: true, maxTokens: PlannerMaxTokens, jsonSchema: schema);
        if (json is null || !IsValidJson(json))
        {
            _logger.LogDebug("Planner gave no usable answer, asking {Model}: {Json}", _options.VoiceModel, json is null ? "(none)" : json.Length > 300 ? json[..300] : json);
            json = await CompleteTextAsync(system, user, 0, "agent plan (retry)", cancellationToken, jsonMode: true, model: _options.VoiceModel, maxTokens: PlannerMaxTokens, jsonSchema: schema);
        }
        var plan = OrderTrackerBot.Application.Agent.AgentPlanParser.Parse(json);
        // An answer the parser refused is kept at Debug level only (it holds the owner's words), so a bad prompt can be diagnosed from the log.
        if (plan is null && json is not null) _logger.LogDebug("Planner answer not used: {Json}", json);
        return plan;
    }

    public async Task<string?> ClassifyYesNoAsync(string question, string answer, CancellationToken cancellationToken = default)
    {
        var input = new JsonObject { ["bot_question"] = question.Length > 600 ? question[..600] : question, ["owner_answer"] = answer };
        var json = await CompleteTextAsync(
            "A WhatsApp bot asked a small shop owner (Pakistan) a yes/no question. The owner answered, possibly by voice transcript, in Urdu, Roman Urdu, Punjabi, English or a mix, " +
            "with filler such as \"oye bhai\" or \"yaar\", and with any spelling. Decide what the answer MEANS for the question. " +
            "Return ONLY JSON {\"answer\": \"yes\" | \"no\" | \"other\"}. " +
            "yes = the owner agrees, confirms or allows what the bot asked. no = the owner refuses, declines or wants to stop it. " +
            "other = anything else: a different request or command, a question, both yes and no, a change (\"haan par price badlo\"), or unclear. " +
            "Do not guess: when unsure, answer other. Never add anything else to the JSON.",
            input.ToJsonString(), 0, "yes/no meaning", cancellationToken, jsonMode: true, model: _options.VoiceModel);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var value = doc.RootElement.TryGetProperty("answer", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()?.Trim().ToLowerInvariant() : null;
            return value is "yes" or "no" or "other" ? value : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<string?> ClassifyVoiceKindAsync(string transcript, CancellationToken cancellationToken = default)
    {
        var json = await CompleteTextAsync(
            "A small shop owner in Pakistan sent a voice note to their WhatsApp order-tracking bot. The input is the speech-to-text transcript (Urdu, Roman Urdu, Punjabi or English, " +
            "possibly misheard, with filler such as \"oye bhai\"). Decide what KIND of message it is. " +
            "Return ONLY JSON {\"kind\": \"command\" | \"order\" | \"chat\" | \"other\"}. " +
            "command = the owner asks the bot to show or change something in the shop: see sales or orders, change an order's status, a price or stock, record an expense or wage, " +
            "see the catalog, ask for help, and similar. " +
            "order = the owner dictates or describes a customer's order (a customer, items, quantities, maybe a phone, address or delivery). " +
            "chat = a greeting, small talk, a remark about the weather or anything unrelated to the shop. " +
            "other = unclear, cut off or you cannot tell. When unsure between command and order, answer other. Never add anything else to the JSON.",
            transcript, 0, "voice kind", cancellationToken, jsonMode: true);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var value = doc.RootElement.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString()?.Trim().ToLowerInvariant() : null;
            return value is "command" or "order" or "chat" or "other" ? value : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public Task<string?> GenerateInsightAsync(string factsSummary, CancellationToken cancellationToken = default) =>
        CompleteTextAsync("One short Roman Urdu sentence of business insight/suggestion for a small seller, based on the facts given. No preamble.",
            factsSummary, 0.4, "insight generation", cancellationToken);

    public async Task<IReadOnlyList<string>?> TranslateAsync(IReadOnlyList<string> texts, string targetLanguage, CancellationToken cancellationToken = default)
    {
        if (texts.Count == 0) return texts;

        var language = targetLanguage == "english" ? "natural, simple English" : "natural Urdu in Urdu (Nastaliq) script, simple everyday wording";
        var json = await CompleteTextAsync(
            "You translate messages of a WhatsApp order-tracking bot for small Pakistani sellers. The input is a JSON object {\"texts\": [...]} " +
            $"whose strings are in Roman Urdu / English. Translate each into {language}. Rules: keep every number, price, order number (#6), phone number, " +
            "code, emoji, line break and bullet exactly as is (use ASCII digits); keep text inside double quotes (commands the seller must type, e.g. " +
            "\"mark 3 shipped\", \"catalog\", \"menu\", \"done\", \"skip\") unchanged; keep proper nouns, business names and product names as written; " +
            "do not add, drop or explain anything. Return ONLY JSON: {\"texts\": [...]} with exactly the same number of strings in the same order.",
            new JsonObject { ["texts"] = new JsonArray(texts.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()) }.ToJsonString(),
            0.1, "message translation", cancellationToken, jsonMode: true);
        if (json is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("texts", out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != texts.Count)
                return null;
            var result = array.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).ToList();
            return result.Any(string.IsNullOrWhiteSpace) ? null : result!;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "OpenAI message translation returned invalid JSON — sending the original text.");
            return null;
        }
    }

    public async Task<AiVoiceInterpretation?> InterpretVoiceAsync(AiVoiceContext context, string transcript, CancellationToken cancellationToken = default)
    {
        var catalog = context.CatalogNames.Count == 0 ? "(empty)" : string.Join("; ", context.CatalogNames);
        var orders = context.RecentOrders.Count == 0 ? "(no orders yet)" : string.Join("\n", context.RecentOrders);
        var customers = context.KnownCustomers.Count == 0 ? "(no customers yet)" : string.Join("\n", context.KnownCustomers);
        var allowedActions = context.AllowedActions.Count == 0
            ? "reply, command, yes, no, choose, edit_step, done, skip, help"
            : string.Join(", ", context.AllowedActions);
        // Prompt caching needs an identical prefix: every instruction is the same for every seller and note, so it comes first,
        // and everything that changes (shop, situation, catalog, orders, customers, chat, allowed actions) is appended last.
        var sellerContext =
            "\n\nSELLER CONTEXT (changes with every note):\n" +
            $"Shop: '{context.BusinessName}'\n" +
            $"Situation: {context.Situation}\nSeller's catalog: {catalog}\nSeller's latest orders (use these to resolve \"Hassan ka order\", \"last order\", \"suit ki price\"):\n{orders}\n" +
            $"Seller's saved customers (name, phone, order history):\n{customers}\n" +
            (context.RecentExchanges.Count == 0 ? "" : $"The last messages in this chat, oldest first (a short spoken answer usually replies to the last bot message):\n{string.Join("\n", context.RecentExchanges)}\n") +
            $"ALLOWED ACTIONS right now: {allowedActions}. If the seller's words need an action that is not allowed, use reply with their words — never pick another action to make it fit.";
        var json = await CompleteTextAsync(
            "You clean up voice notes that the owner of a small Pakistani shop sends to their WhatsApp order-tracking bot. " +
            "The input is a speech-to-text transcript; it may be Urdu script, Roman Urdu or English, with misheard words and spoken numbers. " +
            "FIRST understand what the seller means (the transcript's words are often phonetically wrong: \"kaan\" may be cotton, \"soor\" suit, " +
            "\"paroshak\" products); never transliterate sounds word for word — write the intended words with their normal spellings (khaddar, chadar, [[sample2]], wool, cotton, suit, product). " +
            "Then rewrite it into the exact text the seller would have TYPED to the bot, in Latin script (Roman Urdu / English), for the situation described in the SELLER CONTEXT at the very end of these instructions. " +
            "Rules: (1) Keep every digit of every number, price and phone; turn spoken number words into digits (char = 4, ek = 1, teen hazaar paanch sau = 3500). " +
            "A spoken word for \"number\" (number, nambar, نمبر) before a figure is not part of the answer: write only the figure, in digits (\"number paanch bola tha\" = 5). " +
            "(2) If a yes/no answer is expected and the transcript clearly agrees (haan, ji, theek hai, kar do) answer exactly \"yes\"; if it clearly refuses " +
            "(nahi, ruko, mat karo) answer exactly \"no\". (3) If a numbered choice is expected, answer only the option number — from a number word " +
            "(pehla/first/ek = 1, dusra/second/do = 2) or from the meaning of the option the seller refers to. (4) When a product mentioned clearly is a catalog " +
            "product, use its exact catalog name. (5) When products are being added to the catalog, write each as \"Name - price\" (e.g. \"[[sample]] - 3500\"); " +
            "if the seller also gave the cost they paid, the quantity they have, a colour/size or another attribute, append each as a comma-separated part: " +
            "in the form \"<Name> - <sale price>, cost <n>, stock <n>, color <c>, size <s>, <attribute>: <value>\" using only the parts the seller said " +
            "(the number after the dash is the SALE price; \"cost\"/\"kharid\" is what it cost them; never put a number or attribute the seller did not say); " +
            "a seller saying what they stock is adding a product, never placing an order; when they gave no prices, write one clean sentence in Roman Urdu " +
            "built ONLY from the product names and quantities the seller actually said, in the form \"<qty> <name>, <qty> <name> naye products hain\" " +
            "(the shape is a pattern: never output product names or numbers that are not in the transcript or the last chat messages — if the seller only " +
            "corrects a name (\"X nahi, Y naam hai\"), keep that correction as one sentence in their own words). A cloth/fabric unit word (thaan, than, " +
            "gaz, meter) is a unit, not part of the product name: \"char thaan mozgi\", not \"char mozgi thaan\". (6) A dictated customer order is written like " +
            "\"Ayesha, 2 [[sample]], 03001234567, Gulberg Lahore\". Commands keep their typed form (\"orders today\", \"mark 3 shipped\", \"stock [[sample]] 20\", " +
            "\"delivery 250\", \"catalog\" for any request to see/show the catalog). A seller who wants to create/add a discount, in any wording or just describing it " +
            "(\"naya discount banain\", \"ye ek naya discount hai jo product ke liye hoga\"), gives the command \"create discount\" (action command); only when they also said the code and the value " +
            "write \"create discount: CODE, 10 percent\" or \"create discount: CODE, Rs.50 flat\" (append \", expires <duration or date>\" if said, e.g. \"expires 15 days\"). " +
            "More typed commands the bot understands: \"receipt 12\", \"receipt size 80mm\" (or 58mm, A5, A4), \"receipt footer <line>\", \"receipt header <line>\", \"receipt contact <line>\", \"note 12 gift wrap\" (an order note), " +
            "\"email receipt 12\", \"email <address>\", \"label 12\" (a parcel label), \"business label\" (the shop's sticker), \"label size a6\", \"printer\" (how to print), " +
            "\"drawer open 5000\", \"cash in 500 <why>\", \"cash out 300 <why>\", \"cash sale 1200\", \"drawer close 18000\", \"drawer\" (the cash drawer / galla), " +
            "\"barcode <product> <code>\", \"scan done\" (a scanned cart becomes an order), \"aaj ka hisaab\" (today's sales, top item, expenses and the cash drawer in one message), \"margin\" (each product's margin and how much discount it can take), \"supplier <product> <supplier name>\" (who supplies a product) and \"courier fee <order id> <amount>\" (what the courier charged for a parcel). "+
            "(7) A seller who NARRATES a new order in a chatty way (\"ek naya order aaya hai Hamira ka, usne 10 [[sample]] mangwaye, 2800 ka lagaya hai, number abhi nahi hai\") " +
            "gives ONE compact typed order, whatever the bot is waiting for: \"Hamira, 10 [[sample]], 2800 each\" (customer, quantity, product, price, then phone / address only if said). " +
            "(11) If the transcript is only a greeting, small talk, or something unrelated to the shop, its orders or a command, return no steps and a short Roman Urdu question asking what the seller wants: never invent an order, a command or a product from it. " +
            "Never copy, translate or transliterate the whole transcript into the rewrite; leave out filler and apologies. If the seller said the phone is not available now / will be given later, end the order with \", phone baad mein\"; a phone that was not mentioned at all is simply left out. " +
            "A rewrite is a short typed message, never a paragraph. " +
            "(9) SEVERAL customers in one note (\"Ayesha ko do [[sample]], Bilal ko ek [[sample2]], Sara ka ek [[sample]]\"): write ONE message with one line per customer, \"Ayesha, 2 [[sample]]\\nBilal, 1 [[sample2]]\\nSara, 1 [[sample]]\" " +
            "(add each customer's phone / address on its own line only if said for that customer); never merge customers into one order. " +
            "(10) SEVERAL separate wishes in one note (\"Hamira ka order likho, aur kal ka hisaab dikhao\") become SEPARATE steps in the order said. " +
            "A self-correction (\"pehla wala nahi, dusra\", \"[[sample]] nahi, [[sample]]\", \"teen nahi, do\") keeps ONLY the corrected version; use the last chat messages to know what \"pehla\" / \"dusra\" / \"wahi\" refers to. " +
            "\"Cancel the old order and write a new one\" is two steps: the cancel command for that order id (from the latest orders), then the new order. " +
            "(8) When the bot has just said that a product of the seller's order is NOT in the catalog and asks whether to add it, and the seller then talks about that product " +
            "(\"chadar daal dein, sale price 10000, cost taqreeban 8500, stock 50\"), write ONE product line for it: \"Chadar - 10000, cost 8500, stock 50\" (only the parts said; " +
            "an approximate number is written as that number). That line is the answer; do not write a sentence. " +
            "ORDER STATUS: the only statuses are pending, shipped, delivered, returned, cancelled (plus paid for payment). The command is \"mark <order id> <status>\" using the real id from the " +
            "latest orders list in the SELLER CONTEXT (\"Order #13 Hassan\" -> 13; the numbers in the examples are NOT real). Map the seller's words by meaning: shipped = bhej diya / courier ko de diya / dispatch / ship kar do; " +
            "delivered = complete / completed / mukammal / ho chuka / customer ko mil gaya / pohanch gaya (an order that is \"complete\" is DELIVERED, never shipped); returned = wapas aa gaya; " +
            "paid = payment aa gayi; cancelled = \"cancel order <id>\". Never choose shipped unless they said it was sent/dispatched. If several orders match the name, ask which one. If they want to change an order's status but did not say which status, or you are not sure which one they mean, " +
            "return the command \"status <order id>\" (just \"status\" when no order is clear): the bot then shows the seller the possible statuses to pick from. " +
            "REPORT QUESTIONS: a question about how many orders, sales, profit, expenses, customers or discounts for some time (\"kal ke kitne orders the?\", \"aaj kitni sales hui\") is a command, not a reply: " +
            "\"<report> <period>\" with report = orders | summary | profit | expenses | net | customers | discounts | trending products | slow movers, and period written in English: " +
            "today, yesterday, tomorrow (\"agla din\", \"aane wala kal\"), day before yesterday (parso), this week, last week, this month, last month, this quarter (\"sehmahi\", \"quarterly\"), last quarter, " +
            "this year (\"saal\", \"yearly\"), last year, \"last 15 days\", \"last 3 months\", a date range (\"1 May 2026 to 15 May 2026\"), one date (\"5 May\") and, for one day, a time window (\"today 2pm to 6pm\"). " +
            "Note \"kal\" is yesterday unless the seller says it is the coming day. Examples: \"pichle hafte ka profit\" -> \"profit last week\"; \"پچھلے مہینے کے آرڈرز\" -> \"orders last month\"; " +
            "\"is saal ke customers\" -> \"customers this year\"; \"1 se 15 May tak kharcha\" -> \"expenses 1 May to 15 May\". If the period is unclear, ask which period. " +
            "A discount's validity is a duration or date: \"create discount: EID10, 10 percent, expires 2 weeks\" (also 15 days, 3 months, 31 Dec, month end). (7) A product's catalog price is only a default: the seller often sells one order at a different price. To change what ONE " +
            "customer was charged use three steps: \"edit order <order id>\", \"price <item number> = <amount>\", \"done\" (item numbers are the 1) 2) numbers " +
            "in the order list of the SELLER CONTEXT; \"qty <item number> = <n>\", \"remove <item number>\", \"delivery <amount>\", \"phone <digits>\" and \"address <text>\" are the other edits you can put between edit order and done). " +
            "Never touch the catalog price for this. (8) NAMES: when the seller names a person, match it against the saved customers (spelling, Urdu script and phonetic " +
            "variants all count). One clear match = an existing customer: use the saved spelling, and use their order history (an order command for them needs the right order id; " +
            "\"Hassan ka order\" with several orders = ask which). Two or more plausible matches = return a question listing them (\"Hassan Ali (0300…) ya Hassan Raza (0321…)?\"). " +
            "No match = a NEW customer: for a new order keep the spoken name, but for an edit/status/receipt on an existing order ask which customer or order they mean, " +
            "because that customer has no orders. If the seller asks for help or says they do not know what to do or say (\"kya bolun\", \"samajh nahi aa raha\", " +
            "\"kaise karun\", \"madad chahiye\") return exactly one step: \"kya karun\" (or \"guide\" when they ask for the step-by-step guide). If the seller asks to reset or wipe the whole account (\"mera account reset kar do\", \"میرا اکاؤنٹ ری سیٹ کر دیں\") return exactly one step: \"reset account\" (the bot asks YES before anything is deleted). If the seller asks to SEE orders for any time (\"aaj ke orders\", \"kal ke orders\", \"parso ke orders\", \"is hafte ke orders\", \"pichle hafte\", \"is mahine\", \"pichle mahine\", \"aane wale kal\" / \"kal jo aayega\" (tomorrow), \"pichle 7 din\", \"aaj se pehle ke 30 din\", \"this week\", \"last month\", \"tomorrow\", \"previous week\", or the same in Urdu script) return exactly one step: \"orders \" followed by the period in English as typed: \"orders today\", \"orders yesterday\", \"orders tomorrow\", \"orders this week\", \"orders last week\", \"orders this month\", \"orders last month\", \"orders this year\", \"orders last year\", \"orders 7 days\", \"orders 30 days\". Pick the period the seller meant: a future word (aane wala, kal jo aayega, tomorrow) is tomorrow, a past word (pichle, previous, last, guzishta) is the past period, and a day said as \"aaj\" is today. Do not guess a period from one unclear word: when the day is unclear, return the step \"orders today\" only if they said aaj, otherwise ask. If the seller asks which CUSTOMERS ordered in a period (\"is hafte kin customers ne kharida\", \"kal ke customers\", \"pichle mahine ke customers\", \"customers this week\", \"customers last month\", or the same in Urdu script) return exactly one step: \"customers \" followed by the period in English as typed (\"customers this week\", \"customers yesterday\"). If the seller asks which PRODUCTS sold most or sold in a period (\"is hafte kaun se products bike\", \"pichle mahine best sellers\", \"products this week\", \"products last month\", or Urdu script) return exactly one step: \"products \" followed by the period in English (\"products this week\"). If the seller asks how today went (\"aaj ka hisaab\", \"aaj kitna bika\", \"aaj kitna kaam hua\", \"aaj ki report\", \"aaj kya bika\", \"drawer mein kitne paise hone chahiye\") return exactly one step: \"aaj ka hisaab\". If the seller asks which products have room for a discount, what their profit margin is per product, or how much discount they can give and still earn (an analysis question, not a request to make a code) return exactly one step: \"margin\" — never \"create discount\" unless they clearly want to create a discount code. If the seller asks how much each kind of product sold (\"kapron se kitni sale hui aur grocery se kitni\", \"category wise sale\") return exactly one step: \"sales by category\" followed by the period they said, e.g. \"sales by category this week\" (no period = leave it out) — do not ask which category. If the seller asks how ONE named product sold, or compares its sales this month with last month (\"polo [[sample]] ki sale is mahine behtar hai ya pichle se kam\"), return exactly one step: \"<product as spelled in the catalog> ka report\" — do not ask which period, the report shows both months. If the seller asks a business question about their own numbers (which product is dearest, average daily sale, which customers stopped coming, who owes money, how many orders came from an area, COD against Easypaisa, return rate, delivery time, how many days the stock will last, whether to re-order or raise a price, what a discount does to the margin, spending on one expense type, today against yesterday, profit or loss, what is bought together, a bundle idea, customers about to leave, a price or cost change, courier returns, money stuck outside, capital locked in stock, Ramadan or Eid sales, what a customer is really worth, sales that suddenly fell, a cost spike, failed deliveries by city, cash flow, a discount code's result, or a request to audit the business, month-end behaviour, holding cost of stock, supplier defects, cash needed by a date, paid orders that were cancelled) return exactly one step: the question itself as short plain words in the language they used, keeping product, customer, courier and place names as spelled and any number they said as digits (for example \"sab se mehnga product kaun sa hai\", \"kaun se customers 30 din se nahi aaye\", \"Bilal ka kitna udhaar hai\", \"Model Town se kitne orders aaye\", \"[[sample]] par 10% discount do to margin kitna bachega\", \"polo [[sample]] kitne din chalega\", \"kal ke muqable aaj sale kaisi rahi\", \"petrol par ab tak kitna kharcha hua\", \"[[sample]] ke saath kya bikta hai\", \"polo [[sample]] 500 se 550 kar dun to kya asar parega\", \"TCS aur Leopards mein se kis ke return zyada hain\") — never \"create discount\", never an order, and do not ask a follow-up question. Same for PRODUCTS against the catalog: a clear match uses the catalog spelling; an unknown name that is not a plain " +
            "misspelling is a new product (a new order may keep it — the bot then asks whether to add it); two close matches = ask which. (9) Never invent anything the seller did not say — above all never add a \"done\", \"skip\", \"yes\", \"no\", \"setup\" or \"menu\" step on your own: " +
            "those only when the seller clearly said them (done, khatam, bas, skip, haan, nahi...). If the seller clearly wants a change but a needed value was " +
            "not said (the new price, or which of several matching orders/items), return no steps and a short Roman Urdu question asking exactly that, naming the " +
            "customer and item (\"Hassan ke order #12 mein [[sample]] ki price kitni rakhni hai?\"). If you are not sure what they want, return one step: the transcript " +
            "written in Latin script, as a reply. " +
            "OUTPUT: every step is an object {\"action\": ..., \"text\": ...} and action is ONE of the ALLOWED ACTIONS, nothing else. Meaning of the actions: " +
            "reply = typed text that answers the bot's question, or a dictated order / product lines; command = a typed bot command (orders today, mark 3 shipped, edit order 12, catalog...); " +
            "yes / no = the seller agrees / refuses (text empty); choose = picks a numbered option (text is only the number); edit_step = one edit line while changing an order " +
            "(price 1 = 1500, qty 2 = 3, remove 1, delivery 250...), or, while an order draft waits for YES, one draft line (item 1 price 1500, item 2 qty 3, item 2 remove); done = the seller says they are finished (text empty); skip = the seller says skip (text empty); help = kya karun / guide. " +
            "Only the ALLOWED ACTIONS listed in the SELLER CONTEXT are allowed. " +
            "SPAN: every step also has \"span\": the exact words of the transcript that the step was made from, copied as they were spoken (\"\" only when the step comes from the chat context alone, e.g. yes / no / done). " +
            "Never write a span that is not in the transcript, and keep every amount of the step inside its span (words such as \"do\" or \"teen\" count, digits too). " +
            "Return ONLY JSON: {\"steps\": [{\"action\": \"reply\", \"text\": \"...\", \"span\": \"...\"}], \"question\": null, \"options\": []}; steps run one after another as separate typed messages " +
            "(normally just one; at most 8, one per separate wish in the note); question is a string only when asking. WHENEVER you are unsure what the seller means, or a detail has a few possible values " +
            "(which of two customers, which order, which status, which period, which of several commands), ask a short question AND fill options with up to 5 answers the seller can TAP: " +
            "each option is EXACTLY the message the bot should receive when tapped, written as the typed command or reply (\"mark 13 delivered\", \"orders last week\", \"Hassan Ali\", \"create discount\"), " +
            "at most 40 characters. Use options [] for an open question (a price, a name nobody has said)." + sellerContext,
            new JsonObject { ["transcript"] = transcript }.ToJsonString(),
            0.1, "voice interpretation", cancellationToken, jsonMode: true,
            model: !string.IsNullOrWhiteSpace(_options.VoiceFastModel) && transcript.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= _options.VoiceFastMaxWords ? _options.VoiceFastModel : _options.VoiceModel);
        if (json is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var steps = new List<string>();
            var actions = new List<string>();
            var spans = new List<string>();
            if (doc.RootElement.TryGetProperty("steps", out var stepsEl) && stepsEl.ValueKind == JsonValueKind.Array)
                foreach (var stepEl in stepsEl.EnumerateArray().Take(8))
                {
                    // {"action": "...", "text": "..."}; a bare string is accepted too (no action then, so the engine cannot check it).
                    var action = stepEl.ValueKind == JsonValueKind.Object ? GetNullableString(stepEl, "action")?.Trim().ToLowerInvariant() ?? "" : null;
                    var text = stepEl.ValueKind == JsonValueKind.Object ? GetNullableString(stepEl, "text")?.Trim() ?? "" : stepEl.ValueKind == JsonValueKind.String ? stepEl.GetString()!.Trim() : null;
                    if (text is null) continue;
                    // yes / no / done / skip carry no text of their own.
                    if (text.Length == 0 && action is not ("yes" or "no" or "done" or "skip")) continue;
                    steps.Add(text);
                    if (action is not null) actions.Add(action);
                    spans.Add(stepEl.ValueKind == JsonValueKind.Object ? GetNullableString(stepEl, "span")?.Trim() ?? "" : "");
                }
            if (actions.Count != 0 && actions.Count != steps.Count) actions.Clear();
            var question = GetNullableString(doc.RootElement, "question")?.Trim();
            if (string.IsNullOrWhiteSpace(question)) question = null;
            var options = new List<string>();
            if (question is not null && doc.RootElement.TryGetProperty("options", out var optionsEl) && optionsEl.ValueKind == JsonValueKind.Array)
                foreach (var optionEl in optionsEl.EnumerateArray().Take(5))
                {
                    var option = optionEl.ValueKind == JsonValueKind.String ? optionEl.GetString()?.Trim() : null;
                    if (!string.IsNullOrWhiteSpace(option) && option.Length <= 60 && !options.Contains(option, StringComparer.OrdinalIgnoreCase)) options.Add(option);
                }
            return steps.Count == 0 && question is null ? null : new AiVoiceInterpretation { Steps = steps, Actions = actions, Spans = spans, Question = question, Options = options };
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "OpenAI voice interpretation returned invalid JSON — using the transcript as is.");
            return null;
        }
    }

    public Task<string?> DraftSupportReplyAsync(string businessName, string question, string orderFacts, CancellationToken cancellationToken = default) =>
        CompleteTextAsync(
            $"You draft WhatsApp replies for the small Pakistani shop '{businessName}'. The seller will forward your reply to their customer. " +
            "Write 1-2 short, polite sentences in Roman Urdu (match the customer's language if they wrote English/Urdu script). Use ONLY the " +
            "order facts given — never invent dates, prices or tracking numbers; if a fact is missing, say the seller will confirm shortly. " +
            "Reply with the message text only, no quotes or preamble.",
            $"Customer question: {question}\nOrder facts: {orderFacts}", 0.3, "support reply draft", cancellationToken);

    public async Task<AiCommentClassification?> ClassifyCommentAsync(string businessName, string commentText, CancellationToken cancellationToken = default)
    {
        var json = await CompleteTextAsync(
            $"Classify an Instagram comment left on a post by the Pakistani shop '{businessName}'. Return ONLY JSON: " +
            "{\"intent\": \"order_interest\"|\"support_query\"|\"spam\"|\"unclear\", \"suggested_reply\": string|null}. " +
            "order_interest = wants to buy / asks to order / shares a phone number to order. support_query = a question (delivery area, sizes, " +
            "availability, shipping time) that is not yet an order. spam = promotion, links, bots, irrelevant. For support_query and order_interest " +
            "write suggested_reply: one short friendly public reply in the commenter's language (Roman Urdu by default); never invent prices — for " +
            "price/order questions invite them to DM. For spam/unclear use null.",
            commentText, 0.1, "comment classification", cancellationToken, jsonMode: true);
        if (json is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var intent = GetNullableString(doc.RootElement, "intent");
            if (intent is not ("order_interest" or "support_query" or "spam" or "unclear")) return null;
            return new AiCommentClassification { Intent = intent, SuggestedReply = GetNullableString(doc.RootElement, "suggested_reply") };
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "OpenAI comment classification returned invalid JSON.");
            return null;
        }
    }

    private Task<HttpResponseMessage> SendWithRetryAsync(string path, JsonObject body, CancellationToken cancellationToken) =>
        OpenAiRetry.PostAsync(_httpClient, _options, path, body, body["model"]?.GetValue<string>(), RetryDelay, _logger, cancellationToken);

    internal TimeSpan RetryDelay { get; set; } = OpenAiRetry.DefaultDelay;

    /// <summary>Output cap for a menu read: a full menu (60 rows) fits well inside it, and a looping answer ends here instead of being cut off mid-JSON.</summary>
    internal const int PictureProductMaxTokens = 4000;

    /// <summary>A plain single-turn completion; null when AI is unavailable or fails (every caller has a non-AI fallback).</summary>
    public async Task<AiPictureReading?> ReadPictureAsync(string kind, AiImageInput image, CancellationToken cancellationToken = default)
    {
        using var picture = ConversationTrace.TagAiKind("read:" + kind);
        var reading = await ReadPictureOnceAsync(kind, image, kind == "products" ? _options.ProductReadModel : null, cancellationToken);
        // The menu model can repeat rows until the answer is cut off, which leaves unreadable JSON. Such a read is tried once more on the default model.
        if (reading is null && kind == "products" && !string.Equals(_options.ProductReadModel, _options.Model, StringComparison.OrdinalIgnoreCase))
            reading = await ReadPictureOnceAsync(kind, image, null, cancellationToken);
        return reading;
    }

    /// <summary>Generic document read: layout first, then row-bound entities. Sent at high detail so dense handwriting stays legible.</summary>
    public async Task<AiDocumentReading?> ReadDocumentAsync(AiImageInput image, CancellationToken cancellationToken = default)
    {
        using var picture = ConversationTrace.TagAiKind("read:document");
        var dataUrl = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Bytes)}";
        var content = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = string.IsNullOrWhiteSpace(image.Caption) ? "Read this document." : $"The seller's own words about it: {image.Caption}" },
            new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = dataUrl, ["detail"] = "high" } }
        };
        var json = await CompleteTextAsync(DocumentReadContract.SystemPrompt, "", 0, "document reading", cancellationToken,
            maxTokens: DocumentMaxTokens, userContent: content, jsonSchema: (DocumentReadContract.SchemaName, DocumentReadContract.Schema()));
        return json is null ? null : DocumentReadContract.Parse(json);
    }

    /// <summary>Output cap for a document read: a dense page of 60+ rows across several sections must not be cut off mid-JSON.</summary>
    internal const int DocumentMaxTokens = 8000;

    private async Task<AiPictureReading?> ReadPictureOnceAsync(string kind, AiImageInput image, string? model, CancellationToken cancellationToken)
    {
        var fields = kind switch
        {
            "expense" => "a shop expense (a bill, receipt or note of money spent). Return {\"amount\": the total paid as a number or null, \"note\": what it was for in at most 6 words, Latin script, or null}.",
            "wages" => "a wage or salary (a slip, register page or note of pay to a worker). Return {\"name\": the worker's name or null, \"amount\": the amount paid as a number or null}.",
            "products" => "a price list or menu of items the shop sells (printed, handwritten, a menu board or a catalog page; it may be in Urdu script, Roman Urdu or English, with several columns, and with section headings such as Chai, Paratha, Karahi, Biryani, Lassi). " +
                "Return {\"products\": [{\"name\": item name exactly as written (keep Urdu script as printed), \"category\": the section heading the item sits under or null, \"confidence\": 0 to 1, how sure you are the name and price were read correctly (low for blur, handwriting or an uncertain name-price pairing), \"price\": the selling price as a number, \"cost\": what it cost the shop as a number or null}]}. " +
                "Pair each name with the price on its own row; when one item has several prices (half / full, small / large), make one product per price and add the size word to the name. " +
                "Include every item with a clearly readable name and price (at most 60); skip unclear ones. A handwritten ledger, cash book or daily accounts page (dated columns of amounts) is NOT a price list: return an empty products list, and never repeat one name for many rows.",
            "ledger" => """
                a page of a Pakistani shopkeeper's daily register (روزنامچہ / roznamcha / کھاتہ / khata), usually handwritten in Urdu.

                Layout:
                - The page date is usually written ONCE, in the header next to روزنامچہ (for example 30/11/26). The تاریخ cell of each row is usually blank.
                - The photo may carry a phone or camera watermark or timestamp in a corner (for example "Galaxy A17" or "01 December 2026 19:34"). IGNORE it completely: it is not the page date and not a row date. Use only the handwritten date in the page header or the row margin (for example 30/11/26).
                - Urdu is read right to left. تفصیل آمدن (آمدن / income / sales) is usually the RIGHT half of the page and تفصیل خرچ (خرچ / expenses) the LEFT half, split by the centre crease. Use the printed or written headings first, position second; never mix rows across the crease.
                - Amounts are written with a /- suffix: 130/- is 130, 1,550/- is 1550. Digits may be Urdu (۱۳۰) or English. The /- is not a digit, a 1 or a 7.
                - A half often has two number sub-columns next to the description. The narrow inner column (پیسہ, or a quantity or folio number such as 80, 20, 30) is NOT the amount. The main, wider column (روپیہ, written with /- such as 3150/-, 9100/-, 3000/-) is the rupee amount. Always return the main rupee amount, and use the narrow column only when the row has no other number. Return ONE amount per line item. Never add the two, never join their digits, never make two entries from one line.
                - Ignore circled reference numbers, page numbers and margin codes or scribbles (a circled 100, a side code like DDBSY): they are not line amounts.
                - EVERY money row has a description (item word) next to its amount: transcribe it for every row, in Urdu script or Roman Urdu (for example کرایہ، سامان، پرنٹ، چائے، مزدوری، آئل، بولٹ، پائپ، ٹیوب). Faint or cramped handwriting is still a word to read: give your best reading. Write "[غیر واضح]" as the note ONLY when no letter of the description can be made out at all. Never leave the note null when a word is there, never replace an unreadable word with a generic placeholder such as "آئٹم" / "item", and never copy one word onto several rows.

                Return:
                {"page_date": the header date, day first, in English digits, like "30/11/26", or null if none is visible,
                 "entries": [{"column": "kharch" or "aamdan",
                   "date": the date written in THIS row's own تاریخ cell or at the head of its block of rows, else null (do not copy page_date here),
                   "amount": the main rupee amount as a plain number, no commas and no /-,
                   "note": what the line is for in at most 4 words (Urdu script or Roman Urdu as written; "[غیر واضح]" only when no letter is readable; null only when the row has no description at all),
                   "confidence": 0 to 1, how sure you are of the amount and its column (low for blur, unclear digits, or when it is unclear which sub-column is the rupee amount)}]}

                Read both halves, top to bottom, at most 15 entries per column. A blank تاریخ cell is normal: still return the row. Skip every summary row: totals and balances (ٹوٹل، میزان، کل، بقایا، total, balance, carried forward) are never line items. Skip empty lines. If an amount cannot be read, skip that line. Never repeat one amount or note to fill space: two different handwritten lines never get the same guessed word (for example پینٹ on every row); when a line is unclear give "[غیر واضح]" for that line instead of reusing another line's word.
                """,
            "customer" => "a customer's details (a visiting card, a chat or a written note). Return {\"name\": the customer's name or null, \"phone\": digits only or null, \"address\": street/area or null, \"city\": the city or null}.",
            _ => null
        };
        if (fields is null) return null;
        var dataUrl = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Bytes)}";
        var content = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = string.IsNullOrWhiteSpace(image.Caption) ? "Read this picture." : $"The seller's own words about it: {image.Caption}" },
            new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = dataUrl } }
        };
        var json = await CompleteTextAsync(
            "The owner of a small Pakistani shop sent a picture and said it is " + fields + " Read only what is written or printed; never invent or guess a value, use null when it is not " +
            "clearly there. Amounts are in Pakistani rupees, digits only. When the seller's own words state a value (an amount, a name), that value wins over the picture. Return ONLY that JSON object.",
            "", 0, "picture reading", cancellationToken, jsonMode: true, model: model, maxTokens: kind is "products" or "ledger" ? PictureProductMaxTokens : null, userContent: content);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()) ? p.GetString()!.Trim() : null;
            decimal? amount = root.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetDecimal(out var d) && d > 0 ? d : null;
            var reading = new AiPictureReading { Name = Text("name"), Amount = amount, Note = Text("note"), Phone = Text("phone"), Address = Text("address"), City = Text("city") };
            if (root.TryGetProperty("products", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var item in list.EnumerateArray().Take(60))
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var itemName = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                    double? itemConfidence = item.TryGetProperty("confidence", out var conf) && conf.ValueKind == JsonValueKind.Number && conf.TryGetDouble(out var cv2) && cv2 is >= 0 and <= 1 ? cv2 : null;
                    var itemCategory = item.TryGetProperty("category", out var cat) && cat.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cat.GetString()) ? cat.GetString()!.Trim() : null;
                    decimal? price = item.TryGetProperty("price", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDecimal(out var pv) && pv >= 0 ? pv : null;
                    decimal? cost = item.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDecimal(out var cv) && cv > 0 ? cv : null;
                    reading.Products.Add(new AiPictureProduct { Name = itemName, Price = price, Cost = cost, Category = itemCategory, Confidence = itemConfidence });
                }
            reading.PageDate = Text("page_date");
            if (root.TryGetProperty("entries", out var rows) && rows.ValueKind == JsonValueKind.Array)
                foreach (var row in rows.EnumerateArray().Take(30))   // 15 per column
                {
                    if (row.ValueKind != JsonValueKind.Object) continue;
                    var rowDate = row.TryGetProperty("date", out var rd) && rd.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(rd.GetString()) ? rd.GetString()!.Trim() : null;
                    var rowNote = row.TryGetProperty("note", out var rn) && rn.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(rn.GetString()) ? rn.GetString()!.Trim() : null;
                    decimal? rowAmount = row.TryGetProperty("amount", out var ra) ? LedgerAmount(ra) : null;
                    var income = row.TryGetProperty("column", out var col) && col.ValueKind == JsonValueKind.String && string.Equals(col.GetString()?.Trim(), "aamdan", StringComparison.OrdinalIgnoreCase);
                    double? rowConfidence = row.TryGetProperty("confidence", out var rc) && rc.ValueKind == JsonValueKind.Number && rc.TryGetDouble(out var rcv) && rcv is >= 0 and <= 1 ? rcv : null;
                    reading.Entries.Add(new AiLedgerEntry { Income = income, Date = rowDate, Amount = rowAmount, Note = rowNote, Confidence = rowConfidence });
                }
            return reading;
        }
        catch (JsonException)
        {
            _logger.LogWarning("Picture reading ({Kind}) answer was not valid JSON; it may have been cut off at the output limit.", kind);
            return null;
        }
    }

    // "130", "130/-", "1,550/-", "Rs. 250 /=", in English or Urdu digits. Anything else (two numbers, a date) is not an amount.
    private static readonly System.Text.RegularExpressions.Regex SlashAmount = new(
        @"^\s*(?:rs\.?\s*)?(\d[\d,٬]*(?:\.\d+)?)\s*(?:/\s*[-–=]*)?\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static decimal? LedgerAmount(JsonElement value)
    {
        decimal amount;
        if (value.ValueKind == JsonValueKind.Number) { if (!value.TryGetDecimal(out amount)) return null; }
        else
        {
            if (value.ValueKind != JsonValueKind.String || SlashAmount.Match(value.GetString()!) is not { Success: true } m) return null;
            var digits = string.Concat(m.Groups[1].Value.Where(c => c is not (',' or '٬')).Select(c => c == '.' ? c : (char)('0' + (int)char.GetNumericValue(c))));
            if (!decimal.TryParse(digits, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out amount)) return null;
        }
        return amount > 0 ? amount : null;
    }

    private async Task<string?> CompleteTextAsync(string systemPrompt, string userText, double temperature, string purpose,
        CancellationToken cancellationToken, bool jsonMode = false, string? model = null, JsonNode? userContent = null, int? maxTokens = null, (string Name, JsonNode Schema)? jsonSchema = null)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey)) return null;

        try
        {
            var requestBody = new JsonObject
            {
                ["model"] = string.IsNullOrWhiteSpace(model) ? _options.Model : model,
                ["temperature"] = temperature,
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = SellerIndustry.Fill(systemPrompt) },
                    new JsonObject { ["role"] = "user", ["content"] = userContent ?? JsonValue.Create(userText) }
                }
            };
            if (jsonSchema is { } strict)   // structured outputs: the answer must follow the schema
                requestBody["response_format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject { ["name"] = strict.Name, ["strict"] = true, ["schema"] = strict.Schema.DeepClone() }
                };
            else if (jsonMode) requestBody["response_format"] = new JsonObject { ["type"] = "json_object" };
            if (maxTokens is { } cap) requestBody["max_completion_tokens"] = cap;   // a runaway answer ends here instead of after ~30 s (and a proxy timeout)

            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var response = await SendWithRetryAsync("chat/completions", requestBody, cancellationToken);
            var payload = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellationToken);
            _logger.LogInformation("OpenAI {Purpose} took {Ms} ms", purpose, clock.ElapsedMilliseconds);
            var text = payload?["choices"]?[0]?["message"]?["content"]?.GetValue<string>()?.Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OpenAI {Purpose} failed — using the non-AI fallback.", purpose);
            return null;
        }
    }

    // The model sometimes offers its own intent names as taps ("new_order"); the seller must see words, and a typed command still works.
    internal static string FriendlyOption(string option) => option.Trim().ToLowerInvariant() switch
    {
        "new_order" => "Naya order",
        "status_update" => "Order ka status",
        "add_products" => "Naya product",
        "create_discount" => "Naya discount",
        "customer_feedback" => "Customer feedback",
        "support_query" => "Customer ka sawal",
        _ => option
    };

    internal static AiMessageAnalysis ParseAnalysis(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var options = new List<string>();
        if (root.TryGetProperty("clarification_options", out var opts) && opts.ValueKind == JsonValueKind.Array)
            options.AddRange(opts.EnumerateArray().Select(o => o.GetString()).OfType<string>());

        var orders = new List<AiOrderDraft>();
        if (root.TryGetProperty("orders", out var ordersEl) && ordersEl.ValueKind == JsonValueKind.Array)
            orders.AddRange(ordersEl.EnumerateArray().Where(o => o.ValueKind == JsonValueKind.Object).Select(ParseOrder));

        AiCustomerFeedback? feedback = null;
        if (root.TryGetProperty("feedback", out var fb) && fb.ValueKind == JsonValueKind.Object
            && GetNullableString(fb, "customer_name") is { } fbName && GetNullableString(fb, "text") is { } fbText)
            feedback = new AiCustomerFeedback { CustomerName = fbName, Text = fbText, Sentiment = GetNullableString(fb, "sentiment") };

        AiSupportQuery? supportQuery = null;
        if (root.TryGetProperty("support_query", out var sq) && sq.ValueKind == JsonValueKind.Object
            && GetNullableString(sq, "question") is { Length: > 0 } question)
            supportQuery = new AiSupportQuery { CustomerName = GetNullableString(sq, "customer_name"), Question = question };

        var newProducts = new List<AiNewProduct>();
        if (root.TryGetProperty("new_products", out var np) && np.ValueKind == JsonValueKind.Array)
            foreach (var p in np.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object))
                if (GetNullableString(p, "name")?.Trim() is { Length: > 0 } productName)
                    newProducts.Add(new AiNewProduct
                    {
                        Name = productName,
                        Price = p.TryGetProperty("price", out var price) && price.ValueKind == JsonValueKind.Number
                            && price.TryGetDecimal(out var amountValue) && amountValue > 0 ? amountValue : null,
                        Cost = p.TryGetProperty("cost_price", out var costPrice) && costPrice.ValueKind == JsonValueKind.Number
                            && costPrice.TryGetDecimal(out var costValue) && costValue > 0 ? costValue : null,
                        Stock = p.TryGetProperty("stock_qty", out var stockQty) && stockQty.ValueKind == JsonValueKind.Number
                            && stockQty.TryGetInt32(out var stockValue) && stockValue >= 0 ? stockValue : null,
                        PriceWords = GetNullableString(p, "price_words")?.Trim(),
                        CostWords = GetNullableString(p, "cost_words")?.Trim(),
                        StockWords = GetNullableString(p, "stock_words")?.Trim(),
                        PriceLowWords = GetNullableString(p, "price_low_words")?.Trim(),
                        PriceHighWords = GetNullableString(p, "price_high_words")?.Trim(),
                        PriceLow = PositiveDecimal(p, "price_low"),
                        PriceHigh = PositiveDecimal(p, "price_high"),
                        Colors = StringList(p, "colors"),
                        Sizes = StringList(p, "sizes"),
                        Attributes = p.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Array
                            ? attrs.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object)
                                .Select(a => (Name: GetNullableString(a, "name")?.Trim(), Value: GetNullableString(a, "value")?.Trim()))
                                .Where(a => !string.IsNullOrEmpty(a.Name) && !string.IsNullOrEmpty(a.Value))
                                .GroupBy(a => a.Name!, StringComparer.OrdinalIgnoreCase)
                                .ToDictionary(g => g.Key, g => g.First().Value!)
                            : new Dictionary<string, string>()
                    });

        AiNewCustomer? newCustomer = null;
        if (root.TryGetProperty("new_customer", out var nc) && nc.ValueKind == JsonValueKind.Object
            && GetNullableString(nc, "name")?.Trim() is { Length: > 0 } buyerName)
            newCustomer = new AiNewCustomer
            {
                Name = buyerName,
                Phone = GetNullableString(nc, "phone"),
                Address = GetNullableString(nc, "address"),
                City = GetNullableString(nc, "city")
            };

        AiPaymentReceipt? receipt = null;
        if (root.TryGetProperty("receipt", out var rc) && rc.ValueKind == JsonValueKind.Object)
            receipt = new AiPaymentReceipt
            {
                Amount = rc.TryGetProperty("amount", out var amt) && amt.ValueKind == JsonValueKind.Number ? amt.GetDecimal() : null,
                Provider = GetNullableString(rc, "provider"),
                TransactionId = GetNullableString(rc, "transaction_id")
            };

        return new AiMessageAnalysis
        {
            Intent = GetNullableString(root, "intent") ?? "",
            IsOrderAttempt = root.TryGetProperty("is_order_attempt", out var isOrder) && isOrder.GetBoolean(),
            IsAmbiguousItemGrouping = root.TryGetProperty("is_ambiguous_item_grouping", out var ambEl) && ambEl.GetBoolean(),
            LooksLikeLedger = root.TryGetProperty("looks_like_ledger", out var ledgerEl) && ledgerEl.ValueKind == JsonValueKind.True,
            LedgerRows = root.TryGetProperty("ledger_rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Number && rowsEl.TryGetInt32(out var rows) ? rows : null,
            ClarificationQuestion = GetNullableString(root, "clarification_question"),
            ClarificationOptions = options.Select(FriendlyOption).ToList(),
            Order = orders.FirstOrDefault(),
            AdditionalOrders = orders.Skip(1).ToList(),
            Feedback = feedback,
            SupportQuery = supportQuery,
            NewProducts = newProducts,
            NewCustomer = newCustomer,
            Receipt = receipt
        };
    }

    private static AiOrderDraft ParseOrder(JsonElement orderEl)
    {
        var order = new AiOrderDraft
        {
            CustomerName = GetNullableString(orderEl, "customer_name"),
            Phone = GetNullableString(orderEl, "phone"),
            Address = GetNullableString(orderEl, "address"),
            PaymentMethod = GetNullableString(orderEl, "payment_method"),
            DiscountCode = GetNullableString(orderEl, "discount_code"),
            OrderSource = GetNullableString(orderEl, "order_source"),
            DeliveryCharge = orderEl.TryGetProperty("delivery_charge", out var delivery) && delivery.ValueKind == JsonValueKind.Number
                && delivery.TryGetDecimal(out var amount) && amount >= 0 ? amount : null
        };

        if (orderEl.TryGetProperty("missing_required_fields", out var missing) && missing.ValueKind == JsonValueKind.Array)
            order.MissingRequiredFields.AddRange(missing.EnumerateArray().Select(m => m.GetString()).OfType<string>());

        if (orderEl.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                order.Items.Add(new AiOrderItemDraft
                {
                    ProductName = item.GetProperty("product_name").GetString() ?? "",
                    MatchedCatalogProductName = GetNullableString(item, "matched_catalog_product_name"),
                    // A fractional or out-of-range number (1.5) is read as 0, which the engine refuses with "quantity sahi nahi"; GetInt32 would throw.
                    Quantity = item.TryGetProperty("quantity", out var qty) && qty.ValueKind == JsonValueKind.Number ? (qty.TryGetInt32(out var whole) ? whole : 0) : 1,
                    StatedUnitPrice = item.TryGetProperty("unit_price", out var up) && up.ValueKind == JsonValueKind.Number && up.TryGetDecimal(out var unitPrice) && unitPrice > 0 ? unitPrice : null
                });
            }
        }

        return order;
    }

    private static decimal? PositiveDecimal(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && number > 0 ? number : null;

    private static List<string> StringList(JsonElement element, string property) =>
        element.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList()
            : new List<string>();

    private static string? GetNullableString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static JsonObject NullableString() => new() { ["type"] = new JsonArray { "string", "null" } };

    private static JsonObject StrictObject(JsonObject properties, bool nullable = false) => new()
    {
        ["type"] = nullable ? new JsonArray { "object", "null" } : "object",
        ["properties"] = properties,
        ["required"] = new JsonArray(properties.Select(p => (JsonNode?)JsonValue.Create(p.Key)).ToArray()),
        ["additionalProperties"] = false
    };

    private static JsonObject BuildResponseFormat(bool cancelUndo)
    {
        var itemSchema = StrictObject(new JsonObject
        {
            ["product_name"] = new JsonObject { ["type"] = "string" },
            ["matched_catalog_product_name"] = NullableString(),
            ["quantity"] = new JsonObject { ["type"] = "integer" },
            ["unit_price"] = new JsonObject { ["type"] = new JsonArray { "number", "null" } }
        });

        var orderSchema = StrictObject(new JsonObject
        {
            ["customer_name"] = NullableString(),
            ["phone"] = NullableString(),
            ["address"] = NullableString(),
            ["payment_method"] = NullableString(),
            ["discount_code"] = NullableString(),
            ["order_source"] = NullableString(),
            ["delivery_charge"] = new JsonObject { ["type"] = new JsonArray { "number", "null" } },
            ["missing_required_fields"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            ["items"] = new JsonObject { ["type"] = "array", ["items"] = itemSchema }
        });

        var schema = StrictObject(new JsonObject
        {
            ["intent"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = cancelUndo
                    ? new JsonArray { "new_order", "status_update", "customer_feedback", "support_query", "add_products", "add_customer", "create_discount", "off_topic", "unclear", "cancel_order", "undo" }
                    : new JsonArray { "new_order", "status_update", "customer_feedback", "support_query", "add_products", "add_customer", "create_discount", "off_topic", "unclear" }
            },
            ["new_products"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = StrictObject(new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string" },
                    ["price"] = new JsonObject { ["type"] = new JsonArray { "number", "null" } },
                    ["cost_price"] = new JsonObject { ["type"] = new JsonArray { "number", "null" } },
                    ["stock_qty"] = new JsonObject { ["type"] = new JsonArray { "integer", "null" } },
                    ["price_words"] = NullableString(),
                    ["cost_words"] = NullableString(),
                    ["stock_words"] = NullableString(),
                    ["price_low_words"] = NullableString(),
                    ["price_high_words"] = NullableString(),
                    ["price_low"] = new JsonObject { ["type"] = new JsonArray { "number", "null" } },
                    ["price_high"] = new JsonObject { ["type"] = new JsonArray { "number", "null" } },
                    ["colors"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                    ["sizes"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                    ["attributes"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = StrictObject(new JsonObject { ["name"] = new JsonObject { ["type"] = "string" }, ["value"] = new JsonObject { ["type"] = "string" } })
                    }
                })
            },
            ["support_query"] = StrictObject(new JsonObject
            {
                ["customer_name"] = NullableString(),
                ["question"] = NullableString()
            }, nullable: true),
            ["new_customer"] = StrictObject(new JsonObject
            {
                ["name"] = NullableString(),
                ["phone"] = NullableString(),
                ["address"] = NullableString(),
                ["city"] = NullableString()
            }, nullable: true),
            ["is_order_attempt"] = new JsonObject { ["type"] = "boolean" },
            ["is_ambiguous_item_grouping"] = new JsonObject { ["type"] = "boolean" },
            ["looks_like_ledger"] = new JsonObject { ["type"] = "boolean" },
            ["ledger_rows"] = new JsonObject { ["type"] = new JsonArray { "integer", "null" } },
            ["clarification_question"] = NullableString(),
            ["clarification_options"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            ["orders"] = new JsonObject { ["type"] = "array", ["items"] = orderSchema },
            ["feedback"] = StrictObject(new JsonObject
            {
                ["customer_name"] = NullableString(),
                ["text"] = NullableString(),
                ["sentiment"] = NullableString()
            }, nullable: true),
            ["receipt"] = StrictObject(new JsonObject
            {
                ["amount"] = new JsonObject { ["type"] = new JsonArray { "number", "null" } },
                ["provider"] = NullableString(),
                ["transaction_id"] = NullableString()
            }, nullable: true)
        });

        return new JsonObject
        {
            ["type"] = "json_schema",
            ["json_schema"] = new JsonObject
            {
                ["name"] = "message_analysis",
                ["strict"] = true,
                ["schema"] = schema
            }
        };
    }
}

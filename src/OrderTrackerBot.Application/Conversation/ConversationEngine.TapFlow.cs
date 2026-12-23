using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// The daily jobs by tapping, for a seller who knows no commands and with no AI needed:
// - a new order: tap a customer (or "Naya customer" and type the name), then tap a product, then Save;
// - "Add product" / "Kharcha likhna" / "Tankhwah dena": the very next plain message is that entry ("lawn suit 4500", "kiraya 3000", "Ali 1500");
// - "Paisa lena hai": the unpaid list, each order a tap that marks it paid.
public partial class ConversationEngine
{
    /// <summary>Row id of "➕ Naya customer" in the new-order picker: the command that starts an order for a buyer not saved yet.</summary>
    internal const string NewCustomerForOrderRowId = "naya customer";
    private const int ListRowTitleMax = 24;
    private const int PickerCustomers = 7;
    private const int PickerProducts = 9;
    private const int PickerUnpaid = 9;

    private static readonly Regex TapAmount = new(@"(?<![\d.])(\d{1,3}(?:,\d{3})+|\d+)(?![\d.])", RegexOptions.Compiled);

    /// <summary>"Naya order": the ways to write one, then the saved customers to tap (most recent buyers first) and "Naya customer".</summary>
    private async Task SendNewOrderPickerAsync(Seller seller, SessionContextData ctx, CancellationToken ct)
    {
        // No products yet: a tap-by-tap order would end on an empty list, so the first step is adding products (typing the order still works).
        if (!await _db.Products.AnyAsync(p => p.SellerId == seller.Id && p.IsActive, ct))
        {
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
                MessageTemplates.Get("tapflow.order.nocatalog", Industry(seller).OrderExample), new[] { "add product", "catalog" }, ct);
            return;
        }

        var customers = await _db.Customers.AsNoTracking()
            .Where(c => c.SellerId == seller.Id && c.DeletedAt == null)
            .Select(c => new { c.Id, c.Name, Last = _db.Orders.Where(o => o.CustomerId == c.Id).Max(o => (DateTime?)o.CreatedAt) })
            .OrderByDescending(c => c.Last ?? DateTime.MinValue).ThenByDescending(c => c.Id)
            .Take(PickerCustomers).ToListAsync(ct);

        var customerRows = customers
            .Select(c => new MenuRow($"order for {c.Name}", ShortenChoice("👤 " + c.Name, ListRowTitleMax)))
            .Append(new MenuRow(NewCustomerForOrderRowId, "➕ Naya customer"))
            .ToArray();
        var sections = new[]
        {
            new MenuSection("Customer chunein", customerRows),
            new MenuSection("Aur", new[] { new MenuRow("orders today", "📦 Aaj ke orders"), BackToMenu })
        };
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get("tapflow.order.pick", NewOrderHelpTextFor(seller)), "Customer chunein", sections, ct);
        // A customer not in the 7 shown: the next plain name ("Hina") finds them.
        ctx.TapJob = "order-pick-customer";
    }

    /// <summary>"naya customer": ask for the buyer; the next plain message is saved as the customer and the product picker follows.</summary>
    private async Task StartNewCustomerOrderAsync(Seller seller, SessionContextData ctx, CancellationToken ct)
    {
        ctx.TapJob = "order-customer";
        await ReplyAsync(seller, MessageTemplates.Get("tapflow.customer.ask"), ct);
    }

    internal const string WorkerRowPrefix = "tap-worker:";

    /// <summary>"Tankhwah dena": the shop's workers as taps; a tap asks only the amount. False when there are none yet.</summary>
    private async Task<bool> SendWorkerPickerAsync(Seller seller, CancellationToken ct)
    {
        var staff = await _db.StaffMembers.AsNoTracking().Where(s => s.SellerId == seller.Id && s.IsActive)
            .OrderBy(s => s.Name).Take(PickerProducts).Select(s => s.Name).ToListAsync(ct);
        if (staff.Count == 0) return false;
        var rows = staff.Select(n => new MenuRow(WorkerRowPrefix + n, ShortenChoice("👷 " + n, ListRowTitleMax)))
            .Append(new MenuRow(WorkerRowPrefix, "➕ Naya worker")).ToArray();
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("tapflow.wage.pick"), "Worker chunein",
            new[] { new MenuSection("Workers", rows) }, ct);
        return true;
    }

    internal const string RestockRowPrefix = "tap-restock:";
    internal const string ExpenseCategoryRowPrefix = "tap-expcat:";

    // The usual shop expenses as taps; the word is the expense's category (its first word), so the monthly breakdown groups them.
    private static readonly (string Title, string Category)[] ExpenseCategories =
    {
        ("🏠 Kiraya", "kiraya"), ("💡 Bijli / gas bill", "bill"), ("📦 Packaging", "packaging"),
        ("🚚 Courier / delivery", "courier"), ("☕ Chai / khana", "khana"), ("🧰 Saman / repair", "saman"), ("✍️ Kuch aur", ""),
    };

    /// <summary>"Kharcha likhna": the usual expenses as taps; a tap asks only the amount. Typing "kiraya 3000" straight away still works.</summary>
    private Task SendExpenseCategoriesAsync(Seller seller, CancellationToken ct) =>
        _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("tapflow.expense.pick"), "Kharcha chunein",
            new[] { new MenuSection("Kharcha", ExpenseCategories.Select(c => new MenuRow(ExpenseCategoryRowPrefix + c.Category, c.Title)).ToArray()) }, ct);

    /// <summary>The stock list's products as taps (lowest stock first); a tap asks how many came in.</summary>
    private async Task SendRestockPickerAsync(Seller seller, IReadOnlyList<Product> tracked, CancellationToken ct)
    {
        var rows = tracked.OrderBy(p => p.StockQty).Take(PickerProducts)
            .Select(p => new MenuRow(RestockRowPrefix + p.Id.ToString(CultureInfo.InvariantCulture), ShortenChoice("➕ " + Formatters.ProductLabel(p), ListRowTitleMax)))
            .ToArray();
        if (rows.Length == 0) return;
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("tapflow.restock.pick"), "Maal aaya",
            new[] { new MenuSection("Maal aaya", rows) }, ct);
    }

    /// <summary>"Deliver ho gaye?": orders on the way, each a tap that marks it delivered (by its id, whatever list was shown before).</summary>
    private async Task HandleShippedOrdersAsync(Seller seller, CancellationToken ct)
    {
        var shipped = await _db.Orders.AsNoTracking().Include(o => o.Customer).Include(o => o.Items)
            .Where(o => o.SellerId == seller.Id && o.Status == OrderStatus.Shipped)
            .OrderBy(o => o.ShippedAt ?? o.CreatedAt).Take(PickerUnpaid).ToListAsync(ct);
        if (shipped.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("tapflow.shipped.none"), ct);
            return;
        }
        var lines = shipped.Select(o => $"#{o.Id} {o.Customer?.Name} - {Formatters.ItemsSummary(o)} - {Formatters.Money(o.Total)}");
        var rows = shipped.Select(o =>
        {
            var id = " #" + o.Id.ToString(CultureInfo.InvariantCulture);
            return new MenuRow($"mark #{o.Id} delivered", ShortenChoice("✅ " + (o.Customer?.Name ?? "Order"), ListRowTitleMax - id.Length) + id);
        }).ToArray();
        // Two or more on the way: one row marks them all delivered (after YES, the usual bulk step).
        if (shipped.Count > 1) rows = rows.Append(new MenuRow(DeliverAllRowId, "✅ Sab deliver ho gaye")).ToArray();
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("tapflow.shipped.list", shipped.Count, string.Join("\n", lines)),
            "Delivered karein", new[] { new MenuSection("Deliver ho gaya", rows) }, ct);
    }

    /// <summary>"kiraya har mahine 15000" saves a monthly expense (added on the 1st, from next month); "kiraya har mahine band" stops it.</summary>
    private async Task HandleRecurringExpenseAsync(Seller seller, SessionContextData ctx, ParsedCommand cmd, CancellationToken ct)
    {
        var list = ctx.RecurringExpenses ?? new List<RecurringExpenseData>();
        if (cmd.Text2 == "list")
        {
            await ReplyAsync(seller, list.Count == 0
                ? MessageTemplates.Get("tapflow.recurring.none")
                : MessageTemplates.Get("tapflow.recurring.list", string.Join("\n", list.Select(r =>
                    $"• {(r.IsWage ? "👷 " + r.Note + " (tankhwah)" : r.Note)}: {Formatters.Money(r.Amount)}"))), ct);
            return;
        }
        var note = cmd.Text!;
        var wage = cmd.Text3 == "wage";
        list.RemoveAll(r => r.IsWage == wage && string.Equals(r.Note, note, StringComparison.OrdinalIgnoreCase));
        var shown = wage ? $"{note} ki tankhwah" : note;
        if (cmd.Text2 == "off")
        {
            ctx.RecurringExpenses = list.Count == 0 ? null : list;
            await ReplyAsync(seller, MessageTemplates.Get("tapflow.recurring.off", shown), ct);
            return;
        }
        list.Add(new RecurringExpenseData { Note = note, Amount = cmd.Amount!.Value, IsWage = wage });
        ctx.RecurringExpenses = list;
        await ReplyAsync(seller, MessageTemplates.Get("tapflow.recurring.on", shown, Formatters.Money(cmd.Amount.Value)), ct);
    }

    internal const string PriceRowPrefix = "tap-price:";
    private static readonly System.Text.RegularExpressions.Regex TrackingAnswer = new(@"^(?<c>[\p{L}][\p{L} .&-]{1,20}?)\s*[:,-]?\s*(?<n>[A-Za-z0-9-]{5,30})$",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>"price badlein": the catalog as taps ("✏️ Kurta Rs.2200"); a tap asks only the new price.</summary>
    private async Task HandlePricePickerAsync(Seller seller, CancellationToken ct)
    {
        // MVP cut: the tapped price writes on a bare number with no YES and no undo. Prices change by saying them, which asks first.
        if (_features.MvpOnly)
        {
            await ReplyPriceHowToAsync(seller, ct);
            return;
        }
        var products = await _db.Products.AsNoTracking().Where(p => p.SellerId == seller.Id && p.IsActive)
            .OrderBy(p => p.Name).ThenBy(p => p.Id).Take(PickerProducts).ToListAsync(ct);
        if (products.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("tapflow.order.nocatalog", Industry(seller).OrderExample), ct);
            return;
        }
        var rows = products.Select(p =>
        {
            var price = " " + Formatters.Money(p.Price);
            return new MenuRow(PriceRowPrefix + p.Id.ToString(CultureInfo.InvariantCulture), ShortenChoice("✏️ " + Formatters.ProductLabel(p), ListRowTitleMax - price.Length) + price);
        }).ToArray();
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("tapflow.price.pick"), "Product chunein",
            new[] { new MenuSection("Price badlein", rows) }, ct);
    }

    private Task ReplyPriceHowToAsync(Seller seller, CancellationToken ct) =>
        ReplyAsync(seller, MessageTemplates.Get("model-first.howto.editproduct", Industry(seller).MainName), ct);

    /// <summary>"hisaab time 10": the daily close's hour. 1-11 means evening (10 = 10 pm); 12-23 as typed.</summary>
    private async Task HandleDailyCloseTimeAsync(Seller seller, SessionContextData ctx, int typed, CancellationToken ct)
    {
        var hour = typed is >= 1 and <= 11 ? typed + 12 : typed;
        if (hour is < 12 or > 23)
        {
            await ReplyAsync(seller, MessageTemplates.Get("tapflow.closetime.invalid"), ct);
            return;
        }
        ctx.DailyCloseHour = hour;
        await ReplyAsync(seller, MessageTemplates.Get("tapflow.closetime.set", hour > 12 ? hour - 12 : hour), ct);
    }

    internal const string DeliverAllRowId = "tap-deliver-all";
    internal const string RepeatLastOrder = "🔁 Pichla order";

    /// <summary>"✅ Sab deliver ho gaye": every order on the way, listed for YES; the existing bulk step marks them delivered.</summary>
    private async Task AskDeliverAllShippedAsync(Seller seller, ConversationSession session, SessionContextData ctx, CancellationToken ct)
    {
        var ids = await _db.Orders.Where(o => o.SellerId == seller.Id && o.Status == OrderStatus.Shipped).OrderBy(o => o.Id).Select(o => o.Id).ToListAsync(ct);
        if (ids.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("tapflow.shipped.none"), ct);
            return;
        }
        ctx.BulkStatusOrderIds = ids;
        ctx.BulkStatusAskedAt = _clock.GetUtcNow().UtcDateTime;
        ctx.BulkStatusTarget = "delivered";
        SetState(session, ConversationState.AwaitingBulkStatusConfirmation);
        await AskYesNoAsync(seller, MessageTemplates.Get("tapflow.shipped.all", ids.Count, string.Join(", #", ids)), ct);
    }

    /// <summary>The customer's last order as text items ("2x Kurta (White M), 1x Stole"), from the catalog's current labels; null when she has none.</summary>
    private async Task<string?> LastOrderItemsAsync(Seller seller, OrderForCustomerData target, CancellationToken ct)
    {
        var last = await _db.Orders.AsNoTracking().Include(o => o.Items).Include(o => o.Customer)
            .Where(o => o.SellerId == seller.Id && o.Customer!.Name == target.Name && o.Status != OrderStatus.Cancelled)
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).FirstOrDefaultAsync(ct);
        if (last is null || last.Items.Count == 0) return null;
        var catalog = await LoadCatalogAsync(seller, ct);
        // Only products still in the catalog: a removed one would stop the order on a "product not found" question.
        var still = last.Items.Select(i => (i.Quantity, Entry: catalog.FirstOrDefault(c => c.Product.Id == i.ProductId)))
            .Where(x => x.Entry is not null).ToList();
        return still.Count == 0 ? null : string.Join(", ", still.Select(x => $"{x.Quantity}x {x.Entry!.Label.Replace(",", "")}"));
    }

    /// <summary>Row id of "🔍 Aur products": the next page of the product picker (the same search, if one was typed).</summary>
    internal const string MoreProductsRowId = "tap-more-products";

    /// <summary>
    /// After "order for Sara" with no usual items: the catalog's best sellers as taps; a tap is that product, 1 piece.
    /// 9 a page; "🔍 Aur products" shows the next 9, and a typed name ("lawn") shows only matching products.
    /// </summary>
    private async Task<bool> SendProductPickerAsync(Seller seller, SessionContextData ctx, string prompt, CancellationToken ct, int page = 0, string? filter = null)
    {
        var catalog = await LoadCatalogAsync(seller, ct);
        if (catalog.Count == 0) return false;

        var sold = (await _db.Orders.AsNoTracking().Where(o => o.SellerId == seller.Id)
                .SelectMany(o => o.Items).Where(i => i.ProductId != null)
                .Select(i => new { Id = i.ProductId!.Value, i.Quantity }).ToListAsync(ct))
            .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
        var matching = catalog
            .Where(c => filter is null || c.Label.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => sold.GetValueOrDefault(c.Product.Id)).ThenBy(c => c.Product.Id)
            .Select(c => c.Label).ToList();
        if (matching.Count == 0) return false;
        if (page * PickerProducts >= matching.Count) page = 0; // past the last page: start again
        var labels = matching.Skip(page * PickerProducts).Take(PickerProducts).ToList();
        // List rows hold 24 characters (buttons 20), so names are cut later here.
        var picks = BuildSuggestions(catalog, labels, ListRowTitleMax);
        if (picks.Count == 0) return false;

        ctx.ProductSuggestions = picks;
        ctx.TapCart ??= new List<TapCartItem>();
        ctx.TapPickerPage = page + 1;
        ctx.TapPickerFilter = filter;
        ctx.TapPickerOpen = true;
        var rows = picks.Select(p => new MenuRow(p.Title, p.Title)).ToList();
        var more = matching.Count > (page + 1) * PickerProducts;
        if (more) rows.Add(new MenuRow(MoreProductsRowId, "🔍 Aur products"));
        var body = prompt + "\n\n" + MessageTemplates.Get("tapflow.order.product", catalog.First(c => c.Label == picks[0].Label).Product.Name);
        if (picks.Count > 1) body += "\n\n" + MessageTemplates.Get("tapflow.order.multi", string.Join("\n", picks.Select((p, i) => $"{i + 1}. {p.Title}")));
        if (catalog.Count > PickerProducts) body += "\n" + MessageTemplates.Get("tapflow.order.search", Industry(seller).SearchWord);
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, body, "Product chunein", new[] { new MenuSection("Kai: 1, 3x10 likhein", rows.ToArray()) }, ct);
        return true;
    }

    private static readonly System.Text.RegularExpressions.Regex SearchWords = new(@"^[\p{L}][\p{L} .'’-]{1,29}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The delivery (and, with Features:Discounts, discount) taps under the draft of a tap-by-tap order (the draft's own buttons are Save / Edit / Cancel).</summary>
    private async Task SendOrderExtrasAsync(Seller seller, CancellationToken ct)
    {
        var charge = seller.DefaultDeliveryCharge > 0 ? seller.DefaultDeliveryCharge : 200m;
        var taps = new List<string> { $"🚚 Delivery {charge.ToString("0.##", CultureInfo.InvariantCulture)}", "🆓 Free delivery" };
        if (_features.Discounts) taps.Add("🏷️ Discount 10%");
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get(_features.Discounts ? "tapflow.order.extras" : "tapflow.order.extras.nodiscount"), taps, ct);
    }

    // The cart's buttons; the engine matches on these labels, so they stay in code.
    internal const string CartOneMore = "➕ 1 aur";
    internal const string CartAnotherProduct = "🛍️ Aur product";
    internal const string CartDone = "✅ Order banayein";
    private static readonly string[] CartButtons = { CartOneMore, CartAnotherProduct, CartDone };

    /// <summary>
    /// A tap-by-tap order in progress: a tapped product goes in the cart (1 piece), "➕ 1 aur" or a typed number sets how many,
    /// "🛍️ Aur product" shows the products again, "✅ Order banayein" turns the cart into the usual order draft (confirm, Save).
    /// Anything else leaves the cart and runs as usual. Returns true when handled here.
    /// </summary>
    private async Task<bool> TryTapCartAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, string tapText, CancellationToken ct)
    {
        // "🔁 Pichla order": the customer's last order again, straight to the usual confirm screen (change anything with Edit).
        if (message.Trim() == RepeatLastOrder && ctx.OrderForCustomer is { } repeatFor && session.State == ConversationState.Idle)
        {
            repeatFor.At = DateTime.UtcNow;
            ctx.TapCart = null;
            var again = await LastOrderItemsAsync(seller, repeatFor, ct);
            if (again is null || !await TryHandleOrderForCustomerItemsAsync(seller, session, ctx, again, ct))
                await ReplyAsync(seller, MessageTemplates.Get("tapflow.cart.failed", again ?? repeatFor.Name, Industry(seller).SimpleProductName + " 2"), ct);
            return true;
        }
        if (ctx.TapCart is not { } cart || ctx.OrderForCustomer is not { } target || session.State != ConversationState.Idle) return false;
        var text = message.Trim();
        target.At = DateTime.UtcNow; // each tap keeps the request open

        // A product row's title may end in "…", which normalization rewrites: matched on the tap's raw text.
        if (ctx.ProductSuggestions?.FirstOrDefault(p => p.Title == tapText) is { } tapped)
        {
            var label = tapped.Label.Replace(",", "");
            if (cart.FirstOrDefault(i => i.Label == label) is { } same) same.Qty++;
            else cart.Add(new TapCartItem { Label = label });
            MoveToEnd(cart, label); // "➕ 1 aur" and a typed number act on the product tapped last
            await SendCartAsync(seller, ctx, target.Name, cart, ct);
            return true;
        }
        // "1, 3x10, 5x2": several products of the shown page at once (numbers from the picker body; x = pieces). A lone number is a product
        // while the list is what the seller is looking at ("2" = the second product, 1 piece), and a quantity once the cart is shown.
        // One product has no numbered list, so there a lone number is how many of it.
        if (ctx.ProductSuggestions is { Count: > 0 } shown
            && (TryParseMultiPick(text, shown.Count, loneNumberPicks: ctx.TapPickerOpen && shown.Count > 1)
                ?? (ctx.TapPickerOpen && shown.Count == 1 && TapQuantity(text) is { } onlyOne ? new List<(int Index, int Pieces)> { (0, onlyOne) } : null)) is { } picks)
        {
            foreach (var (index, pieces) in picks)
            {
                var label = shown[index].Label.Replace(",", "");
                if (cart.FirstOrDefault(i => i.Label == label) is { } have) have.Qty += pieces;
                else cart.Add(new TapCartItem { Label = label, Qty = pieces });
                MoveToEnd(cart, label);
            }
            await SendCartAsync(seller, ctx, target.Name, cart, ct);
            return true;
        }
        if (cart.Count > 0 && text == CartOneMore)
        {
            cart[^1].Qty++;
            await SendCartAsync(seller, ctx, target.Name, cart, ct);
            return true;
        }
        if (cart.Count > 0 && !ctx.TapPickerOpen && TapQuantity(text) is { } qty)
        {
            cart[^1].Qty = qty;
            await SendCartAsync(seller, ctx, target.Name, cart, ct);
            return true;
        }
        // "2.5", "3x2.5", "0", "1200", or a list number that is not shown: orders count whole pieces. Said here, with the cart kept as it was.
        if (TapNumberOnly.IsMatch(text) || (text.Length > 0 && text.Split(PickSeparators, StringSplitOptions.RemoveEmptyEntries).All(t => TapNumberOnly.IsMatch(t))))
        {
            if (ctx.TapPickerOpen && ctx.ProductSuggestions is { Count: > 1 } listed)
                await ReplyAsync(seller, MessageTemplates.Get("tapflow.pick.invalid", text, listed.Count), ct);
            else
            {
                await ReplyAsync(seller, MessageTemplates.Get("tapflow.qty.invalid", text), ct);
                if (cart.Count > 0) await SendCartAsync(seller, ctx, target.Name, cart, ct);
            }
            return true;
        }
        if (text == CartAnotherProduct)
        {
            await SendProductPickerAsync(seller, ctx, MessageTemplates.Get("tapflow.cart.more", target.Name), ct);
            return true;
        }
        if (text == MoreProductsRowId)
        {
            await SendProductPickerAsync(seller, ctx, MessageTemplates.Get("tapflow.cart.more", target.Name), ct, ctx.TapPickerPage, ctx.TapPickerFilter);
            return true;
        }
        if (cart.Count > 0 && text == CartDone)
        {
            var items = string.Join(", ", cart.Select(i => $"{i.Qty}x {i.Label}"));
            ctx.TapCart = null;
            if (await TryHandleOrderForCustomerItemsAsync(seller, session, ctx, items, ct))
            {
                if (session.State == ConversationState.AwaitingOrderConfirmation) await SendOrderExtrasAsync(seller, ct);
                return true;
            }
            await ReplyAsync(seller, MessageTemplates.Get("tapflow.cart.failed", items, Industry(seller).SimpleProductName + " 2"), ct);
            return true;
        }
        // A typed word ("lawn") while picking: the products whose name has it. Items with a number ("kurta 2") still go on as typed items.
        if (SearchWords.IsMatch(text) && CommandParser.TryParse(text) is null && !CommandParser.IsAffirmative(text) && !CommandParser.IsNegative(text))
        {
            if (!await SendProductPickerAsync(seller, ctx, MessageTemplates.Get("tapflow.cart.more", target.Name), ct, 0, text))
                await ReplyAsync(seller, MessageTemplates.Get("tapflow.order.nomatch", text), ct);
            return true;
        }

        // Not a cart step: the cart is dropped and the message runs as usual (typed items still go to this customer's order).
        ctx.TapCart = null;
        return false;
    }

    private static readonly System.Text.RegularExpressions.Regex MultiPickToken = new(@"^(\d{1,2})(?:[x×*](\d{1,3}))?$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Only a number, or a list number with pieces, decimals or not; longer digit runs (a phone number) are not a cart step.
    private static readonly Regex TapNumberOnly = new(@"^\d{0,5}(?:[.]\d{1,3})?(?:\s*[x×*]\s*\d{0,5}(?:[.]\d{1,3})?)?(?<=\d)(?:\s*(?:kg|kilo|g|gram|l|ltr|liter|litre|ml|pcs?|pieces?|dozen))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly char[] PickSeparators = { ',', '،', ' ', ';' };

    /// <summary>A typed quantity in the cart: 1 to 999, "2.0" is 2. Null for anything else ("2.5": orders hold whole pieces).</summary>
    internal static int? TapQuantity(string text) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) && n == decimal.Truncate(n) && n is >= 1 and <= 999
            ? (int)n : null;

    /// <summary>
    /// "1, 3x10 5" → (index, pieces) pairs, 0-based; null unless every token is a number of a shown product and there are 2+ tokens or an "x" token.
    /// With <paramref name="loneNumberPicks"/> a single number is a pick too: that product, 1 piece.
    /// </summary>
    internal static List<(int Index, int Pieces)>? TryParseMultiPick(string text, int shown, bool loneNumberPicks = false)
    {
        var tokens = text.Split(PickSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || tokens.Length > 20) return null;
        var result = new List<(int, int)>();
        var hasX = false;
        foreach (var token in tokens)
        {
            var m = MultiPickToken.Match(token);
            if (!m.Success) return null;
            var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var pieces = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 1;
            hasX |= m.Groups[2].Success;
            if (n < 1 || n > shown || pieces < 1) return null;
            result.Add((n - 1, pieces));
        }
        return tokens.Length >= 2 || hasX || loneNumberPicks ? result : null;
    }

    private static void MoveToEnd(List<TapCartItem> cart, string label)
    {
        var item = cart.First(i => i.Label == label);
        cart.Remove(item);
        cart.Add(item);
    }

    private async Task SendCartAsync(Seller seller, SessionContextData ctx, string customer, List<TapCartItem> cart, CancellationToken ct)
    {
        ctx.TapPickerOpen = false;
        var catalog = await LoadCatalogAsync(seller, ct);
        var lines = cart.Select(i =>
        {
            var price = catalog.FirstOrDefault(c => c.Label.Replace(",", "") == i.Label)?.Product.Price;
            return price is { } p ? $"• {i.Qty}x {i.Label} — {Formatters.Money(p * i.Qty)}" : $"• {i.Qty}x {i.Label}";
        });
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get("tapflow.cart", customer, string.Join("\n", lines), cart[^1].Label), CartButtons, ct);
    }

    /// <summary>"Paisa lena hai": after the unpaid list, each order on it as a tap that marks it paid (its list number, as "mark 2 paid" would).</summary>
    private async Task SendMarkPaidPickerAsync(Seller seller, IReadOnlyList<Order> page, int firstNumber, CancellationToken ct)
    {
        var rows = page.Take(PickerUnpaid).Select((o, i) =>
        {
            var money = " " + Formatters.Money(OrderMoney.Balance(o));
            var name = ShortenChoice("✅ " + (o.Customer?.Name ?? "#" + o.Id.ToString(CultureInfo.InvariantCulture)), ListRowTitleMax - money.Length);
            return new MenuRow($"mark {firstNumber + i} paid", name + money);
        }).ToArray();
        if (rows.Length == 0) return;
        await _sender.SendListMessageAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("tapflow.unpaid.pick"), "Paid karein",
            new[] { new MenuSection("Paisa mil gaya", rows) }, ct);
    }

    /// <summary>
    /// "Hina ne 1000 diye": the same step as the AI's payment action (her newest open order, YES first, the balance shown), with no AI call.
    /// No such buyer or nothing owed: said so, as for "Hina ka paisa aa gaya".
    /// </summary>
    private async Task HandleCustomerPartPaymentAsync(Seller seller, ConversationSession session, SessionContextData ctx, ParsedCommand cmd, CancellationToken ct)
    {
        var amount = cmd.Amount!.Value;
        var said = $"{cmd.Text} ne {amount.ToString("0.##", CultureInfo.InvariantCulture)} diye";
        var action = new Ai.TurnAction { Action = Ai.TurnAction.RecordPayment, CustomerName = cmd.Text, Amount = amount };
        if (await ModelPaymentOrderAsync(seller, action, said, ct) is not null
            && await RunTurnActionAsync(seller, session, ctx, action, await LoadCatalogAsync(seller, ct), said, ct, fromScreenshot: false))
            return;
        await HandleCustomerPaidAsync(seller, session, ctx, cmd.Text!, ct, amount);
    }

    /// <summary>"Hina ka paisa aa gaya": her unpaid orders, each a tap that marks it paid. The sentence alone marks nothing.</summary>
    private async Task HandleCustomerPaidAsync(Seller seller, ConversationSession session, SessionContextData ctx, string name, CancellationToken ct, decimal? amount = null)
    {
        var customers = await _db.Customers.AsNoTracking().Where(c => c.SellerId == seller.Id && c.DeletedAt == null).ToListAsync(ct);
        var matched = customers.Where(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matched.Count == 0) matched = customers.Where(c => c.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matched.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("tapflow.paid.nocustomer", name), ct);
            return;
        }

        // Several customers fit the name: their debts are never pooled under one name. The customer (with phone) is asked first, then the order.
        if (matched.Count > 1)
        {
            var said = amount is { } paid ? $"{name} ne {paid.ToString("0.##", CultureInfo.InvariantCulture)} diye" : $"{name} ka paisa aa gaya";
            var action = new Ai.TurnAction { Action = Ai.TurnAction.RecordPayment, CustomerName = name, Amount = amount };
            if (await GuideOrderAsync(seller, session, ctx, action, said, null, ct)) return;
        }

        var ids = matched.Select(c => c.Id).ToList();
        var orders = await _db.Orders.Include(o => o.Customer).Include(o => o.Items)
            .Where(o => o.SellerId == seller.Id && ids.Contains(o.CustomerId) &&o.PaymentStatus == PaymentStatus.Unpaid
                        && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .OrderBy(o => o.CreatedAt).Take(PickerUnpaid).ToListAsync(ct);
        if (orders.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("tapflow.paid.nothing", matched[0].Name), ct);
            return;
        }

        // The taps say "mark 1 paid" ...: their numbers point into this list.
        ctx.LastListOrderIds = orders.Select(o => o.Id).ToList();
        await ReplyAsync(seller, MessageTemplates.Get("tapflow.paid.owes", matched[0].Name, orders.Count, Formatters.Money(orders.Sum(OrderMoney.Balance))), ct);
        ctx.PaidPickOrderIds = orders.Take(PickerUnpaid).Select(o => o.Id).ToList();
        ctx.PaidPickFirstNumber = 1;
        await SendMarkPaidPickerAsync(seller, orders, 1, ct);
    }

    /// <summary>"1 3" or "sab" right after the "Paid karein" picker: the order ids to mark paid; null for anything else (a lone number is not a pick).</summary>
    internal static List<int>? TryParseMarkPaidPick(string text, int firstNumber, IReadOnlyList<int> offered)
    {
        var tokens = text.Split(new[] { ',', '،', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 1 && tokens[0].ToLowerInvariant() is "all" or "sab" or "سب") return offered.ToList();
        if (tokens.Length < 2 || tokens.Length > offered.Count) return null;
        var ids = new List<int>();
        foreach (var token in tokens)
        {
            if (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
            var index = n - firstNumber;
            if (index < 0 || index >= offered.Count || ids.Contains(offered[index])) return null;
            ids.Add(offered[index]);
        }
        return ids;
    }

    /// <summary>
    /// After "Add product": every line of the message is a product, with or without the dash ("lawn suit 4500", "Kurta - 2200, size S/M/L").
    /// All lines products: they go on as product lines and the chain stays on (after Save the next message is read the same way).
    /// Anything else ends the chain and the message runs as usual.
    /// </summary>
    private static string ProductTapAnswer(ConversationSession session, SessionContextData ctx, string message)
    {
        ctx.ProductChain = false;
        if (session.State != ConversationState.Idle) return message;
        var lines = message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return message;
        var asProducts = new List<string>();
        foreach (var line in lines)
        {
            if (CommandParser.TryParseProductLine(line, out ProductLine? _)) asProducts.Add(line);
            else if (CommandParser.TryParseSpacedProductLine(line, out var spaced) && spaced is not null)
                asProducts.Add($"{spaced.Name} - {spaced.Price.ToString("0.##", CultureInfo.InvariantCulture)}");
            else return message;
        }
        ctx.ProductChain = true;
        return string.Join("\n", asProducts);
    }

    /// <summary>The "Kharcha" button asks for a new expense: the usual expenses as taps, without this month's list first.</summary>
    private bool _expensePickerOnly;

    /// <summary>
    /// "📦 Naya product" / "🧾 Order mein" / "💸 Kharcha" (tapped or typed) with no picture waiting for its type: the command that opens that job, so no
    /// model is asked. Null while a picture waits (the label then says what it is), during setup, or when unsaved work or another question is open.
    /// </summary>
    private string? PhotoButtonCommand(Seller seller, ConversationSession session, SessionContextData ctx, string message)
    {
        var command = ButtonWords(message) switch { "naya product" => "add product", "order mein" => "new order", "kharcha" => "expenses", _ => null };
        if (command is null || !seller.OnboardingComplete || ctx.PendingPictureMediaIds is { Count: > 0 }
            || ctx.PendingOrder is not null || ctx.MultiOrders is { Count: > 0 } || ctx.PendingProductJson is not null || ctx.PendingNewProductName is not null) return null;
        // The photo button itself leaves an open pick question; the same words typed there, or another button's "Naya product", answer it.
        var isPhotoButton = PhotoIdleButtons.Contains(message.Trim());
        if (!isPhotoButton && (ctx.ProductSuggestions is { Count: > 0 } || ctx.PendingPriceProducts is { Count: > 0 })) return null;
        if (session.State == ConversationState.AwaitingClarificationChoice && isPhotoButton)
        {
            ctx.ClarificationOptions = null;
            ctx.ClarifiedText = null;
            ctx.ActionChoice = null;
            ctx.GuidedTurn = null;
            SetState(session, ConversationState.Idle);
        }
        if (session.State != ConversationState.Idle) return null;
        ctx.TapJob = null;
        _expensePickerOnly = command == "expenses";
        return command;
    }

    /// <summary>
    /// The one message after a job was tapped ("Naya customer", "Add product", "Kharcha likhna", "Tankhwah dena"): a plain answer is that entry.
    /// Returns true when it was handled here; otherwise <paramref name="message"/> may come back rewritten as the command it means, to run as usual.
    /// A real command, a yes / no, or text that is not such an entry is left alone.
    /// </summary>
    private async Task<(bool Handled, string Message)> TryTapJobAnswerAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        if (PhotoButtonCommand(seller, session, ctx, message) is { } photoButton) return (false, photoButton);
        // A tapped row that starts a job: "➕ Kurta" in the stock list (restock), "🏠 Kiraya" under Kharcha (expense category).
        var tappedRow = message.Trim();
        if (tappedRow.StartsWith(RestockRowPrefix, StringComparison.Ordinal) && int.TryParse(tappedRow[RestockRowPrefix.Length..], out var restockId)
            && await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == restockId && p.SellerId == seller.Id, ct) is { } restocked)
        {
            ctx.TapJob = "restock:" + restockId;
            await ReplyAsync(seller, MessageTemplates.Get("tapflow.restock.ask", Formatters.ProductLabel(restocked)), ct);
            return (true, message);
        }
        // A price row from an older list, after the MVP cut.
        if (_features.MvpOnly && tappedRow.StartsWith(PriceRowPrefix, StringComparison.Ordinal))
        {
            ctx.TapJob = null;
            await ReplyPriceHowToAsync(seller, ct);
            return (true, message);
        }
        if (tappedRow.StartsWith(PriceRowPrefix, StringComparison.Ordinal) && int.TryParse(tappedRow[PriceRowPrefix.Length..], out var priceId)
            && await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == priceId && p.SellerId == seller.Id, ct) is { } priced)
        {
            ctx.TapJob = "price:" + priceId;
            await ReplyAsync(seller, MessageTemplates.Get("tapflow.price.ask", Formatters.ProductLabel(priced), Formatters.Money(priced.Price)), ct);
            return (true, message);
        }
        if (tappedRow == DeliverAllRowId)
        {
            await AskDeliverAllShippedAsync(seller, session, ctx, ct);
            return (true, message);
        }
        if (tappedRow.StartsWith(WorkerRowPrefix, StringComparison.Ordinal))
        {
            var worker = tappedRow[WorkerRowPrefix.Length..];
            ctx.TapJob = worker.Length == 0 ? "wage" : "wage:" + worker;
            await ReplyAsync(seller, worker.Length == 0
                ? MessageTemplates.Get("tapflow.wage.next")
                : MessageTemplates.Get("tapflow.wage.amount", worker), ct);
            return (true, message);
        }
        if (tappedRow.StartsWith(ExpenseCategoryRowPrefix, StringComparison.Ordinal))
        {
            var category = tappedRow[ExpenseCategoryRowPrefix.Length..];
            ctx.TapJob = category.Length == 0 ? "expense" : "expense:" + category;
            await ReplyAsync(seller, category.Length == 0
                ? MessageTemplates.Get("tapflow.expense.next")
                : MessageTemplates.Get("tapflow.expense.amount", category), ct);
            return (true, message);
        }

        if (ctx.TapJob is not { } job) return (false, message);
        ctx.TapJob = null;
        if (job == "product") return (false, ProductTapAnswer(session, ctx, message));
        // After "mark shipped": "TCS 1234567890" is the courier and tracking number.
        if (job == "tracking" && session.State == ConversationState.Idle && TrackingAnswer.Match(message.Trim()) is { Success: true } tracking
            && tracking.Groups["n"].Value.Any(char.IsDigit))
            return (false, $"add tracking: {tracking.Groups["c"].Value.Trim()}, {tracking.Groups["n"].Value}");
        // "price:12": the next number is that product's new price.
        if (!_features.MvpOnly && job.StartsWith("price:", StringComparison.Ordinal) && session.State == ConversationState.Idle && TapAmount.Match(message) is { Success: true } newPrice
            && int.TryParse(job["price:".Length..], out var pricedId)
            && await _db.Products.FirstOrDefaultAsync(p => p.Id == pricedId && p.SellerId == seller.Id, ct) is { } toPrice)
        {
            // A bare number is easy to send by mistake, or days later: the same YES question as any other price change.
            var asked = decimal.Parse(newPrice.Value.Replace(",", ""), CultureInfo.InvariantCulture);
            ctx.ModelEdit = new ModelEditData { Kind = TurnAction.EditProduct, Name = Formatters.ProductLabel(toPrice), ProductId = toPrice.Id, Amount = asked };
            SetState(session, ConversationState.AwaitingModelStatusConfirmation);
            await AskYesNoAsync(seller, MessageTemplates.Get("model-edit.001", Formatters.ProductLabel(toPrice), Formatters.Money(asked), Formatters.Money(toPrice.Price)), ct);
            return (true, message);
        }
        // "restock:12" / "expense:kiraya": the next message is a number ("10", "3000", "3,000 is mahine ka").
        if ((job.StartsWith("restock:", StringComparison.Ordinal) || job.StartsWith("expense:", StringComparison.Ordinal) || job.StartsWith("wage:", StringComparison.Ordinal))
            && session.State == ConversationState.Idle && TapAmount.Match(message) is { Success: true } count)
        {
            var n = count.Value.Replace(",", "");
            if (job.StartsWith("wage:", StringComparison.Ordinal)) return (false, $"{job["wage:".Length..]} ko {n} tankhwah di");
            if (job.StartsWith("restock:", StringComparison.Ordinal))
            {
                var id = int.Parse(job["restock:".Length..], CultureInfo.InvariantCulture);
                if (await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id && p.SellerId == seller.Id, ct) is not { } product) return (false, message);
                return (false, $"stock {Formatters.ProductLabel(product)} +{n}");
            }
            var rest = (message[..count.Index] + " " + message[(count.Index + count.Length)..]).Trim();
            return (false, $"expense {n} {job["expense:".Length..]} {rest}".TrimEnd());
        }
        // "cancel" / "nahi" / "band karo" on the customer list leaves the new order: it is never searched as a customer's name.
        if (job is "order-pick-customer" or "order-customer" && session.State == ConversationState.Idle
            && (CancelWords.Contains(message.Trim()) || CommandParser.IsNegative(message) || StopPhrase.IsMatch(message.Trim())))
        {
            ctx.TapJob = null;
            await ReplyAsync(seller, MessageTemplates.Get("tapflow.order.left"), ct);
            return (true, message);
        }
        if (job.Contains(':')) return (false, message);
        if (session.State != ConversationState.Idle || CommandParser.TryParse(message) is not null
            || CommandParser.IsAffirmative(message) || CommandParser.IsNegative(message))
            return (false, message);

        var text = message.Trim();
        switch (job)
        {
            case "order-pick-customer":
                // Only a plain name: a whole order typed after "Naya order" ("Hina, 2 suit, 0300...") runs as usual.
                if (!SearchWords.IsMatch(text) || text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 3) return (false, message);
                await HandleOrderForCustomerAsync(seller, session, ctx, text, ct);
                return (true, message);

            case "order-customer":
                if (CommandParser.TryParse("customer add " + text) is not { Kind: CommandKind.CustomerAdd } add) return (false, message);
                await ReplyAsync(seller, await SaveNewCustomerAsync(seller, new Ai.AiNewCustomer { Name = add.Text!, Phone = add.Text2, Address = add.Text3, City = add.Text4 }, ct), ct);
                await HandleOrderForCustomerAsync(seller, session, ctx, add.Text!, ct);
                return (true, message);

            case "expense":
            case "wage":
            {
                var amount = TapAmount.Match(text);
                if (!amount.Success) return (false, message);
                var number = amount.Value.Replace(",", "");
                var words = (text[..amount.Index] + " " + text[(amount.Index + amount.Length)..]).Trim();
                words = Regex.Replace(words, @"\s+", " ");
                if (words.Length == 0) return (false, message);
                var rewritten = job == "expense" ? $"expense {number} {words}" : $"{words} ko {number} tankhwah di";
                var meant = CommandParser.TryParse(rewritten)?.Kind;
                return meant == (job == "expense" ? CommandKind.Expense : CommandKind.Wage) ? (false, rewritten) : (false, message);
            }
        }
        return (false, message);
    }
}

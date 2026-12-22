using OrderTrackerBot.Application.Time;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

// Read-only customer views (mockup screens 6c-6e), reached through the "Customers" menu.
public partial class ConversationEngine
{
    private const int CustomerPageSize = 10;
    private const int DefaultLoyalThreshold = 5;

    private const int RestoreWindowDays = 30;

    private IQueryable<Customer> SellerCustomers(Seller seller) =>
        _db.Customers.Include(c => c.Orders).Where(c => c.SellerId == seller.Id && c.DeletedAt == null);

    private static int ActiveOrderCount(Customer c) => c.Orders.Count(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned);
    private static decimal TotalSpent(Customer c) => c.Orders.Where(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned).Sum(o => o.Total);

    private async Task HandleCustomerListAsync(Seller seller, SessionContextData ctx, CancellationToken ct, int page = 0)
    {
        // Count, sort and page in the database: only the customers on this page (10) are loaded, never every customer with all their orders.
        var all = _db.Customers.Where(c => c.SellerId == seller.Id && c.DeletedAt == null);
        var total = await all.CountAsync(ct);

        if (total == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("customers.001"), ct);
            return;
        }

        if (page * CustomerPageSize >= total) page = 0;
        var shown = await all
            .Select(c => new
            {
                c.Id, c.Name, c.Phone,
                Active = c.Orders.Count(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            })
            .OrderByDescending(x => x.Active).ThenBy(x => x.Name).ThenBy(x => x.Id)
            .Skip(page * CustomerPageSize).Take(CustomerPageSize)
            .ToListAsync(ct);
        ctx.CustomerListPage = page;
        ctx.LastListCustomerIds = shown.Select(c => c.Id).ToList();
        var lines = shown.Select((c, i) => TextHygiene.PinLine($"{i + 1} ", c.Name, $" - {c.Phone ?? "—"} - {c.Active} orders"));
        var hasMore = total > (page + 1) * CustomerPageSize;
        await ReplyAsync(seller,
            MessageTemplates.Get("customers.002", total, (page > 0 ? $" — page {page + 1}" : ""), string.Join("\n", lines), (hasMore ? $" \"more\" agle {CustomerPageSize} ke liye." : "")), ct);
    }

    private async Task HandleCustomerDetailAsync(Seller seller, SessionContextData ctx, ParsedCommand cmd, CancellationToken ct)
    {
        Customer? customer = null;
        if (cmd.Number is { } n && ctx.LastListCustomerIds is { } ids && n >= 1 && n <= ids.Count)
            customer = await SellerCustomers(seller).FirstOrDefaultAsync(c => c.Id == ids[n - 1], ct);

        if (customer is null)
        {
            var wanted = cmd.Text!.ToLower();
            // Find the best match in the database (most active orders first), then load just that customer with their orders.
            var matchId = await _db.Customers
                .Where(c => c.SellerId == seller.Id && c.DeletedAt == null && (c.Name.ToLower().Contains(wanted) || (c.Phone ?? "").Contains(wanted)))
                .OrderByDescending(c => c.Orders.Count(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned))
                .ThenBy(c => c.Id)
                .Select(c => (int?)c.Id).FirstOrDefaultAsync(ct);
            if (matchId is { } id)
                customer = await SellerCustomers(seller).FirstOrDefaultAsync(c => c.Id == id, ct);
        }

        if (customer is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("customers.003", cmd.Text), ct);
            return;
        }

        var orders = customer.Orders.Where(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned).OrderByDescending(o => o.CreatedAt).ToList();
        var threshold = (await _db.LoyaltyRules.Where(r => r.SellerId == seller.Id && r.IsActive).Select(r => (int?)r.OrderThreshold).FirstOrDefaultAsync(ct))
                        ?? DefaultLoyalThreshold;

        var lines = new List<string> { $"👤 {customer.Name}", "" };
        if (!string.IsNullOrWhiteSpace(customer.Phone)) lines.Add($"📞 {customer.Phone}");
        var place = string.Join(", ", new[] { customer.Address, customer.City }.Where(v => !string.IsNullOrWhiteSpace(v)));
        if (place.Length > 0) lines.Add($"📍 {place}");
        lines.Add($"🛍️ Total orders: {orders.Count}");
        lines.Add($"💰 Total spent: {Formatters.Money(orders.Sum(o => o.Total))}");
        if (orders.Count >= threshold) lines.Add("⭐ Status: Loyal customer");
        if (orders.Count > 0)
        {
            var days = (SellerClock.LocalToday(null, DateTime.UtcNow) - SellerClock.LocalToday(null, orders[0].CreatedAt)).Days;
            lines.Add(days == 0
                ? MessageTemplates.Get("customer-card.last.today", Formatters.Status(orders[0].Status))
                : MessageTemplates.Get("customer-card.last.days", days, Formatters.Status(orders[0].Status)));
        }
        if (!string.IsNullOrWhiteSpace(customer.Notes)) lines.Add($"📝 {customer.Notes}");
        lines.AddRange(await CustomFieldLinesAsync(seller, CustomFieldEntity.Customer, customer.Id, ct));

        if (orders.Count > 0)
        {
            var recentIds = orders.Take(3).Select(x => x.Id).ToList();
            var recent = await _db.Orders.Include(o => o.Items).Where(o => recentIds.Contains(o.Id)).ToListAsync(ct);
            lines.Add("");
            lines.Add("Recent orders:");
            lines.AddRange(orders.Take(3).Select((o, i) =>
                $"{i + 1}. {Formatters.ItemsSummary(recent.First(x => x.Id == o.Id))} - {Formatters.Money(o.Total)} - {Formatters.Status(o.Status)}"));
        }

        lines.Add("");
        var listIndex = ctx.LastListCustomerIds?.IndexOf(customer.Id) ?? -1;
        lines.Add($"\"delete customer {(listIndex >= 0 ? (listIndex + 1).ToString() : customer.Name.ToLower())}\" se remove kar sakte hain.");
        await ReplyAsync(seller, string.Join("\n", lines), ct);
        await OfferFieldsButtonAsync(seller, ctx, CustomFieldEntity.Customer, customer.Id, customer.Name, ct);
    }

    /// <summary>
    /// The customers a typed reference means: a list number, else every customer whose name or phone is exactly it, else every customer whose name contains it.
    /// More than one is never resolved by guessing (lowest Id, most orders): the caller shows <see cref="SendCustomerPickListAsync"/>.
    /// </summary>
    private async Task<List<Customer>> FindCustomerMatchesAsync(Seller seller, SessionContextData ctx, string text, int? number, CancellationToken ct)
    {
        if (number is { } n && ctx.LastListCustomerIds is { } ids && n >= 1 && n <= ids.Count)
            return await SellerCustomers(seller).Where(c => c.Id == ids[n - 1]).ToListAsync(ct);

        var wanted = text.ToLower();
        var live = _db.Customers.Where(c => c.SellerId == seller.Id && c.DeletedAt == null);
        var exact = await live.Where(c => c.Name.ToLower() == wanted || c.Phone == text).OrderBy(c => c.Id).Select(c => c.Id).Take(GuidedChoiceLimit).ToListAsync(ct);
        var found = exact.Count > 0 ? exact
            : await live.Where(c => c.Name.ToLower().Contains(wanted)).OrderBy(c => c.Name).ThenBy(c => c.Id).Select(c => c.Id).Take(GuidedChoiceLimit).ToListAsync(ct);
        if (found.Count > 0) return await SellerCustomers(seller).Where(c => found.Contains(c.Id)).OrderBy(c => c.Name).ThenBy(c => c.Id).ToListAsync(ct);
        return _features?.SemanticMatching == true && await SemanticCustomerMatchAsync(seller, text, ct) is { } semantic ? new List<Customer> { semantic } : new List<Customer>();
    }

    /// <summary>"Usman" is two saved customers: they are listed with their phones, numbered, and the numbers answer "delete customer 2".</summary>
    private async Task SendCustomerPickListAsync(Seller seller, SessionContextData ctx, string wanted, IReadOnlyList<Customer> matches, string commandWord, CancellationToken ct)
    {
        ctx.LastListCustomerIds = matches.Select(c => c.Id).ToList();
        var lines = matches.Select((c, i) => $"{i + 1}. {c.Name}{(string.IsNullOrWhiteSpace(c.Phone) ? "" : $" ({c.Phone})")}");
        await ReplyAsync(seller, MessageTemplates.Get("customers.dup", wanted, matches.Count, string.Join("\n", lines), commandWord), ct);
    }

    // "remove customer list" / "delete all customers": a whole list is never deleted; say how to remove one customer instead.
    private static readonly HashSet<string> BulkCustomerWords = new(StringComparer.OrdinalIgnoreCase) { "list", "lists", "all", "sab", "customers", "customer", "saare", "sabhi" };

    // Screen 6f: soft delete with confirm; restorable for 30 days, then purged along with its orders.
    private async Task HandleDeleteCustomerRequestAsync(Seller seller, ConversationSession session, SessionContextData ctx, ParsedCommand cmd, CancellationToken ct)
    {
        if (BulkCustomerWords.Contains(cmd.Text!.Trim()))
        {
            await ReplyAsync(seller, MessageTemplates.Get("customers.012"), ct);
            return;
        }

        var matches = await FindCustomerMatchesAsync(seller, ctx, cmd.Text!, cmd.Number, ct);
        if (matches.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("customers.003", cmd.Text), ct);
            return;
        }
        if (matches.Count > 1)
        {
            await SendCustomerPickListAsync(seller, ctx, cmd.Text!.Trim(), matches, "delete customer", ct);
            return;
        }
        var customer = matches[0];

        ctx.DeleteCustomerId = customer.Id;
        SetState(session, ConversationState.AwaitingDeleteCustomerConfirmation);
        await AskYesNoAsync(seller,
            MessageTemplates.Get("customers.004", customer.Name, ActiveOrderCount(customer), Formatters.Money(TotalSpent(customer)), RestoreWindowDays), ct);
    }

    private async Task HandleDeleteCustomerConfirmationAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var id = ctx.DeleteCustomerId;
        ctx.DeleteCustomerId = null;
        SetState(session, ConversationState.Idle);

        if (!CommandParser.IsAffirmative(message))
        {
            await ReplyAsync(seller, MessageTemplates.Get("customers.005"), ct);
            return;
        }

        await PurgeExpiredCustomersAsync(seller, ct);
        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == id && c.SellerId == seller.Id, ct);
        if (customer is null) return;

        customer.DeletedAt = DateTime.UtcNow;
        await ReplyAsync(seller,
            MessageTemplates.Get("customers.006", customer.Name, customer.Name.ToLower(), RestoreWindowDays), ct);
    }

    private async Task HandleRestoreCustomerAsync(Seller seller, string name, CancellationToken ct)
    {
        var wanted = name.ToLower();
        var cutoff = SellerClock.DaysAgoUtc(RestoreWindowDays, DateTime.UtcNow);
        var customer = (await _db.Customers.Include(c => c.Orders)
                .Where(c => c.SellerId == seller.Id && c.DeletedAt != null && c.DeletedAt >= cutoff).ToListAsync(ct))
            .OrderByDescending(c => c.DeletedAt)
            .FirstOrDefault(c => c.Name.ToLower() == wanted || c.Name.ToLower().Contains(wanted) || c.Phone == name);

        if (customer is null)
        {
            await ReplyAsync(seller, MessageTemplates.Get("customers.007", name, RestoreWindowDays), ct);
            return;
        }

        customer.DeletedAt = null;
        await ReplyAsync(seller, MessageTemplates.Get("customers.008", customer.Name, ActiveOrderCount(customer)), ct);
    }

    private async Task PurgeExpiredCustomersAsync(Seller seller, CancellationToken ct)
    {
        var cutoff = SellerClock.DaysAgoUtc(RestoreWindowDays, DateTime.UtcNow);
        var expired = await _db.Customers.Where(c => c.SellerId == seller.Id && c.DeletedAt != null && c.DeletedAt < cutoff).ToListAsync(ct);
        if (expired.Count == 0) return;
        var ids = expired.Select(c => c.Id).ToList();
        _db.Orders.RemoveRange(await _db.Orders.Where(o => o.SellerId == seller.Id && ids.Contains(o.CustomerId)).ToListAsync(ct));
        await _db.SaveChangesAsync(ct);
        _db.Customers.RemoveRange(expired);
    }

    private async Task HandleCustomerSearchAsync(Seller seller, string query, CancellationToken ct)
    {
        var wanted = query.ToLower();
        // Pick the best 5 ids in SQL, then load only those customers (with orders, for the spend total).
        var topIds = await _db.Customers
            .Where(c => c.SellerId == seller.Id && c.DeletedAt == null && (c.Name.ToLower().Contains(wanted) || (c.Phone ?? "").Contains(wanted)))
            .OrderByDescending(c => c.Orders.Count(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned))
            .ThenBy(c => c.Id).Select(c => c.Id).Take(5).ToListAsync(ct);
        var loaded = await SellerCustomers(seller).Where(c => topIds.Contains(c.Id)).ToListAsync(ct);
        var matches = topIds.Select(id => loaded.First(c => c.Id == id)).ToList();

        if (matches.Count == 0)
        {
            await ReplyAsync(seller, MessageTemplates.Get("customers.009", query), ct);
            return;
        }

        var lines = matches.Select(c => $"👤 {c.Name} - {c.Phone ?? "—"} - {ActiveOrderCount(c)} orders - {Formatters.Money(TotalSpent(c))}");
        var partial = matches.All(c => !c.Name.Equals(query, StringComparison.OrdinalIgnoreCase) && c.Phone != query) ? MessageTemplates.Get("customers.011", query) : "";
        await ReplyAsync(seller,
            MessageTemplates.Get("customers.010", matches.Count, partial, string.Join("\n", lines), matches[0].Name.ToLower()), ct);
    }
}

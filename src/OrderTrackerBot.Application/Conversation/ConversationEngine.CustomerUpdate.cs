using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

// "Sara ka phone 0300…", "customer Sara address House 5": one-line customer corrections, undoable.
public partial class ConversationEngine
{
    private async Task HandleCustomerUpdateAsync(Seller seller, SessionContextData ctx, ParsedCommand cmd, CancellationToken ct)
    {
        var wanted = cmd.Text!.Trim();
        var key = NormalizePhrase(wanted);
        var customers = await _db.Customers.Where(c => c.SellerId == seller.Id && c.DeletedAt == null).ToListAsync(ct);
        var matches = customers.Where(c => string.Equals(c.Name, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = customers.Where(c => c.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        // "wahi ka address …" right after an update of a customer: the customer just handled, for ten minutes.
        if (RecentCustomerFor(ctx, wanted) is { } recentId && customers.FirstOrDefault(c => c.Id == recentId) is { } recent)
            matches = new List<Customer> { recent };

        if (matches.Count == 0)
        {
            ctx.LastAmbiguousCustomerText = null;
            await ReplyAsync(seller, MessageTemplates.Get("customers.003", wanted), ct);
            return;
        }
        // A name that matched several customers before: the seller's earlier pick (used from the second time) answers it without the list.
        if (matches.Count > 1 && LearnedCustomerFor(ctx, key) is { } learnedId && matches.FirstOrDefault(c => c.Id == learnedId) is { } learned)
            matches = new List<Customer> { learned };
        if (matches.Count > 1)
        {
            ctx.LastAmbiguousCustomerText = key;
            await ReplyAsync(seller,
                MessageTemplates.Get("customer-update.001", wanted, matches.Count, string.Join("\n", matches.Select(c => $"• {c.Name}{(string.IsNullOrWhiteSpace(c.Phone) ? "" : $" ({c.Phone})")}")), matches[0].Name, cmd.Text2), ct);
            return;
        }

        var customer = matches[0];
        // The seller typed the exact name after the list: that is their pick for the ambiguous name.
        if (ctx.LastAmbiguousCustomerText is { } ambiguous && string.Equals(customer.Name, wanted, StringComparison.OrdinalIgnoreCase))
            LearnCustomerPick(ctx, ambiguous, customer.Id);
        ctx.LastAmbiguousCustomerText = null;
        await ApplyCustomerUpdateAsync(seller, ctx, customer, cmd.Text2!, cmd.Text3, ct);
    }

    /// <summary>Changes one field of one customer the caller has already resolved (by name above, or by id after a model YES).</summary>
    private async Task ApplyCustomerUpdateAsync(Seller seller, SessionContextData ctx, Customer customer, string field, string? value, CancellationToken ct)
    {
        RememberCustomer(ctx, customer.Id);
        var previous = field switch { "phone" => customer.Phone, "address" => customer.Address, "city" => customer.City, "email" => customer.Email, "group" => customer.PriceGroup, _ => customer.Name };
        _db.ActionLogs.Add(new ActionLog
        {
            SellerId = seller.Id, ActionType = ActionType.CustomerUpdated,
            PayloadJson = JsonSerializer.Serialize(new { CustomerId = customer.Id, Field = field, Previous = previous })
        });
        switch (field)
        {
            case "phone": customer.Phone = value; break;
            case "address": customer.Address = value; break;
            case "city": customer.City = value; break;
            case "email": customer.Email = value; break;
            case "group": customer.PriceGroup = value == "regular" ? null : value; break;
            default: customer.Name = value!; break;
        }

        var label = field switch { "phone" => "phone", "address" => "address", "city" => "shehar", "email" => "email", "group" => "price group", _ => "naam" };
        await ReplyAsync(seller,
            MessageTemplates.Get("customer-update.002", (field == "name" ? previous : customer.Name), label, value, (string.IsNullOrWhiteSpace(previous) ? "" : $" (pehle: {previous})")), ct);
        SuggestNext($"order for {customer.Name}", $"{customer.Name} ka order");
    }

    /// <summary>"customer add Sara, Model Town, 0300…": a buyer saved without an order (no undo: retype the details to change them).</summary>
    private async Task HandleCustomerAddAsync(Seller seller, ParsedCommand cmd, CancellationToken ct)
    {
        var name = cmd.Text!.Trim();
        await ReplyAsync(seller, await SaveNewCustomerAsync(seller, new Ai.AiNewCustomer { Name = name, Phone = cmd.Text2, Address = cmd.Text3, City = cmd.Text4 }, ct), ct);
        SuggestNext($"order for {name}", $"{name} ka order");
    }

    private async Task UndoCustomerUpdateAsync(Seller seller, ActionLog log, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(log.PayloadJson);
        var id = doc.RootElement.GetProperty("CustomerId").GetInt32();
        var field = doc.RootElement.GetProperty("Field").GetString();
        var previous = doc.RootElement.GetProperty("Previous").GetString();
        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == id && c.SellerId == seller.Id, ct);
        if (customer is null) return;
        switch (field)
        {
            case "phone": customer.Phone = previous; break;
            case "address": customer.Address = previous; break;
            case "city": customer.City = previous; break;
            case "email": customer.Email = previous; break;
            case "group": customer.PriceGroup = previous; break;
            default: customer.Name = previous ?? customer.Name; break;
        }
        await ReplyAsync(seller, MessageTemplates.Get("customer-update.003", customer.Name, field, previous ?? "(khali)"), ct);
    }
}

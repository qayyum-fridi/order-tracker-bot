using System.Globalization;
using System.Text;

namespace OrderTrackerBot.Application.Vision;

/// <summary>Builds the mobile confirmation preview from a <see cref="DocumentPlan"/>: shared date once, counts and totals per section, ❓ only for illegible rows.</summary>
public static class DocumentPreviewBuilder
{
    /// <summary>Interactive button labels for the confirmation; the typed YES / NO remain valid.</summary>
    public const string SaveLabel = "✅ Haan, save karein";
    public const string CancelLabel = "❌ Cancel";

    public static string Build(DocumentPlan plan, int notSavedOrders = 0, int notSavedIncome = 0)
    {
        var sb = new StringBuilder();
        if (plan.Date is not null) sb.AppendLine($"📅 Date: {plan.Date}");

        if (plan.Orders.Count > 0)
        {
            var items = plan.Orders.Sum(o => o.Items.Count);
            var total = plan.Orders.Select(o => o.Total).Where(t => t is not null).Sum(t => t!.Value);
            sb.AppendLine($"📦 Orders: {plan.Orders.Count} ({items} items) — {Money(total)}");
            foreach (var o in plan.Orders)
                sb.AppendLine($"   • {o.CustomerName ?? o.Phone} — {o.Items.Count} item(s) — {Money(o.Total)}"
                    + (o.AdvancePaid is null ? "" : $" — adv {Money(o.AdvancePaid)}")
                    + (o.Balance is null ? "" : $" — baqi {Money(o.Balance)}"));
        }

        if (plan.Customers.Count > 0)
        {
            sb.AppendLine($"👤 Customers: {plan.Customers.Count}");
            foreach (var c in plan.Customers)
                sb.AppendLine($"   • {c.Name ?? c.Phone}{(c.Phone is null || c.Name is null ? "" : $" ({c.Phone})")}");
        }

        if (plan.Products.Count > 0)
        {
            var updates = plan.Products.Count(p => p.IsUpdate);
            sb.AppendLine($"🏷️ Products: {plan.Products.Count}{(updates > 0 ? $" ({updates} update)" : "")}");
            foreach (var p in plan.Products)
            {
                var price = p.SellingPrice is not null ? Money(p.SellingPrice)
                    : p.PriceOptions.Count == 2 ? $"price ? ({p.PriceOptions[0]:0.##} ya {p.PriceOptions[1]:0.##})" : "price ?";
                var mark = p.IsUpdate ? $" (update: {Money(p.ExistingPrice)} → {Money(p.SellingPrice)})" : "";
                sb.AppendLine($"   • {p.Name} — {price}{mark}");
            }
        }

        if (plan.Ledger.Count > 0)
        {
            var income = plan.Ledger.Where(l => l.Income).Sum(l => l.Amount ?? 0);
            var expense = plan.Ledger.Where(l => !l.Income).Sum(l => l.Amount ?? 0);
            sb.AppendLine($"📒 Income: {Money(income)} ({plan.Ledger.Count(l => l.Income)} rows)");
            sb.AppendLine($"📒 Expense: {Money(expense)} ({plan.Ledger.Count(l => !l.Income)} rows)");
        }

        if (notSavedOrders + notSavedIncome > 0)
            sb.AppendLine($"ℹ️ Photo se save nahi honge: orders {notSavedOrders}, income {notSavedIncome} (type karke bhejein)");

        if (plan.Illegible.Count > 0)
        {
            sb.AppendLine($"❓ Ghair wazeh: {plan.Illegible.Count}");
            foreach (var line in plan.Illegible)
                sb.AppendLine($"   ❓ {line}");
        }

        foreach (var q in plan.Questions)
            sb.AppendLine($"❔ {q}");

        sb.AppendLine();
        sb.Append($"{SaveLabel} ya YES | {CancelLabel} ya NO");
        return sb.ToString();
    }

    private static string Money(decimal? amount) =>
        amount is null ? "—" : "Rs. " + amount.Value.ToString("#,0.##", CultureInfo.InvariantCulture);
}

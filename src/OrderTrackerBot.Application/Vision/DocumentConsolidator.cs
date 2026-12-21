using System.Globalization;
using System.Text.RegularExpressions;
using OrderTrackerBot.Application.Ai;

namespace OrderTrackerBot.Application.Vision;

/// <summary>Deterministic text-to-value rules for what the reader copies as written: Eastern digits, Rs / /- suffixes, phone shapes.</summary>
public static class DocumentNormalizer
{
    private static readonly Regex Suffix = new(
        @"^\s*(?:rs\.?|روپے|روپیہ)\s*|\s*(?:/\s*[-–=]*|=+|روپے|روپیہ)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PlainNumber = new(@"^\d+(?:\.\d{1,2})?$", RegexOptions.CultureInvariant);
    private static readonly Regex Shorthand = new(@"^(\d+(?:\.\d{1,2})?)\s*k$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Multiply = new(@"^(\d+(?:\.\d{1,2})?)\s*(?:x|×|\*|@)\s*(\d+(?:\.\d{1,2})?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>"40/-" → 40, "۱۲۰/-" → 120, "Rs 1,550" → 1550. The "/" is a suffix, never read as a digit. Null for anything that is not one amount.</summary>
    public static decimal? Amount(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = AsciiDigits(raw).Trim();
        // "3 x 450 = 1350/-": the figure printed after the last "=" is the amount (a bare trailing "=" is just the suffix).
        var eq = s.LastIndexOf('=');
        if (eq >= 0 && s[(eq + 1)..].Any(char.IsAsciiDigit)) s = s[(eq + 1)..];
        s = Suffix.Replace(s, "").Replace(",", "").Replace("٬", "").Trim();
        var k = Shorthand.Match(s);
        if (k.Success) return Num(k.Groups[1].Value) * 1000m;
        var m = Multiply.Match(s);
        if (m.Success) return Num(m.Groups[1].Value) * Num(m.Groups[2].Value);
        return PlainNumber.IsMatch(s) ? Num(s) : null;
    }

    private static decimal Num(string s) => decimal.Parse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    /// <summary>Pakistani mobile as 03XXXXXXXXX; +92 / 92 prefixes and spaces, dashes or Eastern digits are accepted. Null when the shape is not a mobile number.</summary>
    public static string? Phone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var d = new string(AsciiDigits(raw).Where(char.IsAsciiDigit).ToArray());
        if (d.Length >= 14 && d.StartsWith("00", StringComparison.Ordinal)) d = d[2..];      // 0092… dialling prefix
        if (d.Length == 13 && d.StartsWith("920", StringComparison.Ordinal)) d = d[2..];    // +92 0300… (trunk 0 kept by the sender)
        if (d.Length == 12 && d.StartsWith("92", StringComparison.Ordinal)) d = "0" + d[2..];
        else if (d.Length == 10 && d[0] == '3') d = "0" + d;
        return d.Length == 11 && d.StartsWith("03", StringComparison.Ordinal) ? d : null;
    }

    /// <summary>Maps Urdu (U+06F0…) and Arabic-Indic (U+0660…) digits to ASCII; everything else is untouched.</summary>
    public static string AsciiDigits(string s)
    {
        var chars = s.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (c is >= '\u06F0' and <= '\u06F9') chars[i] = (char)('0' + (c - '\u06F0'));
            else if (c is >= '\u0660' and <= '\u0669') chars[i] = (char)('0' + (c - '\u0660'));
        }
        return new string(chars);
    }

    /// <summary>Case- and spacing-insensitive key for matching names.</summary>
    public static string NameKey(string? s) => Regex.Replace((s ?? "").Trim().ToLowerInvariant(), @"\s+", " ");
}

public sealed record ExistingProduct(string Name, decimal Price);

public sealed class PlannedItem
{
    public string? Name { get; init; }
    public decimal? Qty { get; init; }
    public decimal? UnitPrice { get; init; }
    public decimal? Total { get; init; }
}

public sealed class PlannedOrder
{
    public string? CustomerName { get; set; }
    public string? Phone { get; set; }
    public string? City { get; set; }
    public List<PlannedItem> Items { get; } = new();
    /// <summary>Sum of item totals; null when any item total is unknown.</summary>
    /// <summary>Total printed on the sheet, used when the item totals are not all readable.</summary>
    public decimal? StatedTotal { get; set; }
    public decimal? AdvancePaid { get; set; }
    public decimal? BalanceDue { get; set; }
    /// <summary>Sum of item totals when every item has one, else the printed total.</summary>
    public decimal? Total => Items.Count > 0 && Items.All(i => i.Total is not null) ? Items.Sum(i => i.Total!.Value) : StatedTotal;
    /// <summary>Balance as printed; otherwise total minus advance when both are known.</summary>
    public decimal? Balance => BalanceDue ?? (Total is { } t && AdvancePaid is { } a ? Math.Max(0, t - a) : null);
}

public sealed class PlannedCustomer
{
    public string? Name { get; init; }
    public string? Phone { get; init; }
    public string? City { get; init; }
    public string? Address { get; init; }
    public decimal? OpeningBalance { get; init; }
}

public sealed class PlannedProduct
{
    public string? Name { get; init; }
    public decimal? SellingPrice { get; init; }
    public decimal? CostPrice { get; init; }
    public string? Category { get; init; }
    /// <summary>Both unlabelled prices when the list does not say which column is the selling price; empty otherwise. SellingPrice is null then.</summary>
    public IReadOnlyList<decimal> PriceOptions { get; init; } = Array.Empty<decimal>();
    /// <summary>Price already on file for the same name; null when the product is new.</summary>
    public decimal? ExistingPrice { get; init; }

    public bool IsNew => ExistingPrice is null;
    /// <summary>"(update)" only when an existing product's price will change.</summary>
    public bool IsUpdate => ExistingPrice is not null && SellingPrice is not null && SellingPrice != ExistingPrice;
}

public sealed class PlannedLedgerLine
{
    public bool Income { get; init; }
    public string? Description { get; init; }
    public decimal? Amount { get; init; }
    public string? Date { get; init; }
}

/// <summary>The consolidated, ready-to-confirm view of one document. Nothing is saved from it until the seller says YES.</summary>
public sealed class DocumentPlan
{
    public IReadOnlyList<string> DocumentTypes { get; init; } = Array.Empty<string>();
    /// <summary>Shared page date, shown once in the preview header.</summary>
    public string? Date { get; init; }
    public List<PlannedOrder> Orders { get; } = new();
    public List<PlannedCustomer> Customers { get; } = new();
    public List<PlannedProduct> Products { get; } = new();
    public List<PlannedLedgerLine> Ledger { get; } = new();
    /// <summary>Single clear questions for the seller (for example, two unlabelled price columns).</summary>
    public List<string> Questions { get; } = new();
    /// <summary>Rows the reader could not read well enough: kept with whatever text is readable, shown with ❓.</summary>
    public List<string> Illegible { get; } = new();
}

/// <summary>Stage 3: groups, dedupes, normalises and matches the reader's rows. Pure code, no AI and no database.</summary>
public static class DocumentConsolidator
{
    public const double LowConfidence = 0.5;

    public static DocumentPlan Consolidate(AiDocumentReading reading, IReadOnlyList<ExistingProduct> existingProducts)
    {
        var plan = new DocumentPlan { DocumentTypes = reading.DocumentTypes, Date = Clean(reading.PageDate) };

        // Orders: one per customer, so a customer's rows on the same sheet become one multi-item order.
        var orders = new Dictionary<string, PlannedOrder>();
        // A name that appears with exactly one phone elsewhere on the sheet joins that customer's order, even on rows where the phone is not read.
        var phoneByName = reading.Orders
            .Select(o => (Name: DocumentNormalizer.NameKey(Clean(o.CustomerName)), Phone: DocumentNormalizer.Phone(o.Phone)))
            .Where(x => x.Name.Length > 0 && x.Phone is not null)
            .GroupBy(x => x.Name)
            .Where(g => g.Select(x => x.Phone).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Phone!);
        foreach (var o in reading.Orders)
        {
            var name = Clean(o.CustomerName);
            var where = Where(o);
            var phone = DocumentNormalizer.Phone(o.Phone) ?? (name is null ? null : phoneByName.GetValueOrDefault(DocumentNormalizer.NameKey(name)));
            if (phone is null && name is null)
            {
                plan.Illegible.Add($"{where}: naam ya phone nahi padha gaya");
                continue;
            }
            var key = phone ?? "name:" + DocumentNormalizer.NameKey(name);
            if (!orders.TryGetValue(key, out var order))
                orders[key] = order = new PlannedOrder { CustomerName = name, Phone = phone, City = CityOf(o.City) };
            order.CustomerName ??= name;
            order.Phone ??= phone;
            order.City ??= CityOf(o.City);
            order.StatedTotal ??= DocumentNormalizer.Amount(o.TotalAmount);
            order.AdvancePaid ??= DocumentNormalizer.Amount(o.AdvancePaid);
            order.BalanceDue ??= DocumentNormalizer.Amount(o.BalanceDue);
            foreach (var it in o.Items)
                order.Items.Add(ToItem(it));
            if (o.Confidence < LowConfidence) plan.Illegible.Add($"{where}: {name ?? phone}");
        }
        plan.Orders.AddRange(orders.Values);

        // Customers: dedupe by phone, then by name.
        var seen = new HashSet<string>();
        foreach (var c in reading.Customers)
        {
            var phone = DocumentNormalizer.Phone(c.Phone);
            var name = Clean(c.Name);
            if (phone is null && name is null) { plan.Illegible.Add($"{Where(c)}: naam nahi padha gaya"); continue; }
            if (!seen.Add(phone ?? "name:" + DocumentNormalizer.NameKey(name))) continue;
            plan.Customers.Add(new PlannedCustomer
            {
                Name = name, Phone = phone, City = CityOf(c.City) ?? CityNormalizer.FindIn(c.Address), Address = Clean(c.Address),
                OpeningBalance = DocumentNormalizer.Amount(c.OpeningBalance)
            });
            if (c.Confidence < LowConfidence) plan.Illegible.Add($"{Where(c)}: {name ?? phone}");
        }

        // Products: dedupe by name, match against the seller's catalogue, ask once when two prices cannot be told apart.
        var existing = existingProducts.GroupBy(p => DocumentNormalizer.NameKey(p.Name)).ToDictionary(g => g.Key, g => g.First().Price);
        var productKeys = new HashSet<string>();
        var askedPrice = false;
        foreach (var p in reading.Products)
        {
            var name = Clean(p.Name);
            if (name is null) { plan.Illegible.Add($"{Where(p)}: naam nahi padha gaya"); continue; }
            if (!productKeys.Add(DocumentNormalizer.NameKey(name))) continue;

            var selling = DocumentNormalizer.Amount(p.SellingPrice);
            var alt = DocumentNormalizer.Amount(p.AltPrice);
            // Two unlabelled prices: which column is the selling price is the seller's call. Neither is picked per row; both are kept and shown.
            var ambiguous = selling is not null && alt is not null && selling != alt && !SectionOf(reading, p.Section).HasPriceRole;
            if (ambiguous && !askedPrice)
            {
                askedPrice = true;
                plan.Questions.Add($"Is list mein do price columns hain (pehli row: {selling:0.##} aur {alt:0.##}). Selling price kaunsa column hai: pehla ({selling:0.##}) ya doosra ({alt:0.##})?");
            }

            plan.Products.Add(new PlannedProduct
            {
                Name = name,
                SellingPrice = ambiguous ? null : selling,
                PriceOptions = ambiguous ? new[] { selling!.Value, alt!.Value } : Array.Empty<decimal>(),
                CostPrice = DocumentNormalizer.Amount(p.CostPrice),
                Category = Clean(p.Category),
                ExistingPrice = existing.TryGetValue(DocumentNormalizer.NameKey(name), out var old) ? old : null
            });
            if (p.Confidence < LowConfidence) plan.Illegible.Add($"{Where(p)}: {name}");
        }

        // Ledger: money in and out, one amount per row (the primary); the second column is shown, never added in.
        foreach (var e in reading.LedgerEntries)
        {
            var amount = DocumentNormalizer.Amount(e.PrimaryAmount);
            var description = Clean(e.Description);
            if (amount is null) { plan.Illegible.Add($"{Where(e)}: rakam nahi padha gaya"); continue; }
            // An unknown type is never guessed as expense: the row is shown as ❓ and kept out of the totals.
            var income = EntryKind(e.EntryType);
            if (income is null) { plan.Illegible.Add($"{Where(e)}: income ya expense nahi pata"); continue; }
            plan.Ledger.Add(new PlannedLedgerLine
            {
                Income = income.Value,
                Description = description ?? "[ghair wazeh]",
                Amount = amount,
                Date = Clean(e.Date)
            });
            if (e.Confidence < LowConfidence) plan.Illegible.Add($"{Where(e)}: {description ?? "[ghair wazeh]"}");
        }

        return plan;
    }

    private static bool? EntryKind(string? type) => type?.Trim().ToLowerInvariant() switch
    {
        "income" => true,
        "expense" => false,
        _ => null
    };

    private static string? CityOf(string? raw) => CityNormalizer.Normalize(Clean(raw));

    private static PlannedItem ToItem(AiDocumentItem it)
    {
        var qty = DocumentNormalizer.Amount(it.Qty);
        var unit = DocumentNormalizer.Amount(it.UnitPrice);
        var total = DocumentNormalizer.Amount(it.Total) ?? (qty is not null && unit is not null ? qty * unit : null);
        return new PlannedItem { Name = Clean(it.Name), Qty = qty, UnitPrice = unit, Total = total };
    }

    private static AiDocumentSection SectionOf(AiDocumentReading reading, string? name) =>
        reading.Sections.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) ?? new AiDocumentSection();

    private static string Where(AiDocumentRow row) =>
        (row.Section is null ? "Sheet" : row.Section) + (row.Row is null ? "" : $" qatar {row.Row}");

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

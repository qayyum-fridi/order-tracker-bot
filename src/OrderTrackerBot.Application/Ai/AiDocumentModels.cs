namespace OrderTrackerBot.Application.Ai;

/// <summary>
/// Generic reading of any shop document photo. Stage 1 is the layout (types, sections, column roles); stage 2 is the rows, each bound to its
/// section and row number. Amounts and phones stay as written here; <see cref="OrderTrackerBot.Application.Vision.DocumentNormalizer"/> turns them into numbers.
/// </summary>
public sealed class AiDocumentReading
{
    /// <summary>Any of: ledger_income_expense, customer_list, order_sheet, product_catalog, supplier_bill, receipt, unknown.</summary>
    public List<string> DocumentTypes { get; set; } = new();
    public string? PageDate { get; set; }
    public List<AiDocumentSection> Sections { get; set; } = new();
    public List<AiDocumentOrder> Orders { get; set; } = new();
    public List<AiDocumentCustomer> Customers { get; set; } = new();
    public List<AiDocumentProduct> Products { get; set; } = new();
    public List<AiDocumentLedgerEntry> LedgerEntries { get; set; } = new();
}

/// <summary>One table, column block or half-page of the document, columns left to right.</summary>
public sealed class AiDocumentSection
{
    public string? Name { get; set; }
    public List<AiDocumentColumn> Columns { get; set; } = new();

    /// <summary>True when the section names a role for at least one price column (selling_price or cost_price).</summary>
    public bool HasPriceRole => Columns.Any(c => c.Role is "selling_price" or "cost_price" or "unit_price");
}

public sealed record AiDocumentColumn(string? Header, string Role);

/// <summary>Base for every row-bound entity: the section and 1-based row it was read from, and how sure the reader is.</summary>
public abstract class AiDocumentRow
{
    public string? Section { get; set; }
    public int? Row { get; set; }
    public double Confidence { get; set; } = 1;
}

public sealed class AiDocumentItem
{
    public string? Name { get; set; }
    public string? Qty { get; set; }
    public string? UnitPrice { get; set; }
    public string? Total { get; set; }
}

public sealed class AiDocumentOrder : AiDocumentRow
{
    public string? CustomerName { get; set; }
    public string? Phone { get; set; }
    public string? City { get; set; }
    public string? Status { get; set; }
    public string? Date { get; set; }
    public string? TotalAmount { get; set; }
    public string? AdvancePaid { get; set; }
    public string? BalanceDue { get; set; }
    public List<AiDocumentItem> Items { get; set; } = new();
}

public sealed class AiDocumentCustomer : AiDocumentRow
{
    public string? Name { get; set; }
    public string? Phone { get; set; }
    public string? City { get; set; }
    public string? Address { get; set; }
    public string? OpeningBalance { get; set; }
}

public sealed class AiDocumentProduct : AiDocumentRow
{
    public string? Name { get; set; }
    public string? SellingPrice { get; set; }
    public string? CostPrice { get; set; }
    /// <summary>A second price column the reader could not label.</summary>
    public string? AltPrice { get; set; }
    public string? Stock { get; set; }
    public string? Category { get; set; }
    public string? Size { get; set; }
    public string? Color { get; set; }
}

public sealed class AiDocumentLedgerEntry : AiDocumentRow
{
    /// <summary>"income" or "expense".</summary>
    public string? EntryType { get; set; }
    public string? Description { get; set; }
    public string? PrimaryAmount { get; set; }
    public string? SecondaryAmount { get; set; }
    public string? Date { get; set; }
}

/// <summary>The closed list of column roles the reader may assign. Anything else is stored as "other".</summary>
public static class DocumentRoles
{
    public static readonly string[] All =
    {
        "item_name", "customer_name", "phone", "city", "address", "quantity", "unit_price", "total", "cost_price", "selling_price",
        "paid_amount", "balance_due", "opening_balance", "stock", "category", "size", "color", "date", "status", "amount",
        "description", "unknown", "other"
    };

    public static string Normalize(string? role) =>
        !string.IsNullOrWhiteSpace(role) && Array.IndexOf(All, role.Trim().ToLowerInvariant()) >= 0 ? role.Trim().ToLowerInvariant() : "other";
}

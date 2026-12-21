using System.Text.Json;
using System.Text.Json.Nodes;
using OrderTrackerBot.Application.Ai;

namespace OrderTrackerBot.Infrastructure.Ai;

/// <summary>The vision prompt, strict output schema and response parser for the generic document read (stages 1 and 2).</summary>
public static class DocumentReadContract
{
    public const string SchemaName = "shop_document";

    public const string SystemPrompt =
        "You read ONE photo of a small Pakistani shop's paper document and return JSON only. The document may be a handwritten or printed " +
        "ledger (income and expense, Urdu or English), a customer list, an order sheet or book, a product or price list, or a supplier bill; one photo can mix types.\n" +
        "STAGE 1 - layout first, before any row:\n" +
        "1. document_types: one or more of ledger_income_expense, customer_list, order_sheet, product_catalog, supplier_bill, receipt, unknown.\n" +
        "2. sections: every table, column block or half-page (left and right of a spread, income and expense halves). For each: its name or null, and its columns left to right, " +
        "each with the header as written (null if none) and a role from: item_name, customer_name, phone, city, address, quantity, unit_price, total, cost_price, " +
        "selling_price, paid_amount, balance_due, opening_balance, stock, category, size, color, date, status, amount, description, unknown, other. " +
        "A price column with no readable header is role unknown.\n" +
        "3. Margin noise is NOT a row: totals, running balances, carried-forward lines, side-margin sums, crossed-out lines, page numbers and circled reference numbers. Never output them as entities.\n" +
        "STAGE 2 - rows, each bound to its section and its row number (1 = top row of that section). A value belongs only to the row it sits on; never move a value up or down a row. " +
        "Use null for anything not visible; never guess, never repeat one value for several rows.\n" +
        "- orders: one entry per customer; several items under one name (even on consecutive rows) are one order with several items. customer_name, phone, city, items [name, qty, unit_price, total], total_amount (printed total, or null), advance_paid (ایڈوانس / وصول, or null), balance_due (بقایا, or null), status, date.\n" +
        "- customers: name, phone, city, address, opening_balance.\n" +
        "- products: name, selling_price, cost_price, alt_price (a second, unlabelled price on the same row), stock, category, size, color.\n" +
        "- ledger_entries: entry_type \"income\" or \"expense\" (آمدن / فروخت / وصولی = income; خرچ / ادائیگی / بل = expense; if unclear, use \"unknown\"), description, primary_amount (the main amount of the row), secondary_amount (a second number on the same row, or null), date.\n" +
        "PHOTO CONDITIONS: the photo may be sideways, upside down, angled, two open pages, or a WhatsApp screenshot with a status bar or keyboard; read the rows as they run on the paper and ignore phone UI. A cut-off edge row is read only where its text is fully visible; never complete a cut-off word.\n" +
        "HUMAN EDITS: a crossed-out or scribbled-out row is not a row: skip it. An overwritten number is read as its final corrected value. An arrow or line from one item to another belongs to the row it points to; never copy one value to two rows.\n" +
        "MIXED SCRIPTS: one row can mix Urdu labels, Roman Urdu quantities and English headers; read each cell as written.\n" +
        "AMOUNTS: keep shorthand as printed (\"2.5k\", \"3 x 450 = 1350\", \"1,250/-\"); never compute or strip them yourself. A digit you cannot read clearly is \"[ghair wazeh]\" with confidence below 0.5, never a guess.\n" +
        "PHONES AND CITIES: copy phones as printed (0300-1234567 and +92 300 1234567 are both fine). Copy the city as written; an address may contain it.\n" +
        "Amounts: copy the digits exactly as printed, as text: \"40/-\", \"۱۲۰/-\", \"Rs 1,550\". Do not compute or strip anything; Urdu or Eastern digits are fine. Phones as printed.\n" +
        "Text: keep Urdu script and handwritten labels as read. If a word is unreadable write \"[ghair wazeh]\" as its value and give that row confidence below 0.5.\n" +
        "Extract every row from top to bottom across all sections and pages; never stop halfway down a dense page. confidence is 0 to 1 per row.\n" +
        "Return ONLY the JSON object.";

    public static JsonObject Schema()
    {
        var item = Strict(new JsonObject { ["name"] = NullableString(), ["qty"] = NullableString(), ["unit_price"] = NullableString(), ["total"] = NullableString() });
        return Strict(new JsonObject
        {
            ["document_types"] = StringArray(),
            ["page_date"] = NullableString(),
            ["sections"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = Strict(new JsonObject
                {
                    ["name"] = NullableString(),
                    ["columns"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = Strict(new JsonObject { ["header"] = NullableString(), ["role"] = new JsonObject { ["type"] = "string" } })
                    }
                })
            },
            ["orders"] = ArrayOf(Row(new JsonObject
            {
                ["customer_name"] = NullableString(), ["phone"] = NullableString(), ["city"] = NullableString(),
                ["items"] = new JsonObject { ["type"] = "array", ["items"] = item }, ["status"] = NullableString(), ["date"] = NullableString(),
                ["total_amount"] = NullableString(), ["advance_paid"] = NullableString(), ["balance_due"] = NullableString()
            })),
            ["customers"] = ArrayOf(Row(new JsonObject
            {
                ["name"] = NullableString(), ["phone"] = NullableString(), ["city"] = NullableString(),
                ["address"] = NullableString(), ["opening_balance"] = NullableString()
            })),
            ["products"] = ArrayOf(Row(new JsonObject
            {
                ["name"] = NullableString(), ["selling_price"] = NullableString(), ["cost_price"] = NullableString(), ["alt_price"] = NullableString(),
                ["stock"] = NullableString(), ["category"] = NullableString(), ["size"] = NullableString(), ["color"] = NullableString()
            })),
            ["ledger_entries"] = ArrayOf(Row(new JsonObject
            {
                ["entry_type"] = new JsonObject { ["type"] = "string" }, ["description"] = NullableString(), ["primary_amount"] = NullableString(),
                ["secondary_amount"] = NullableString(), ["date"] = NullableString()
            }))
        });
    }

    /// <summary>Parses the model's JSON. Null when the text is not a JSON object; a missing list is simply empty.</summary>
    public static AiDocumentReading? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var reading = new AiDocumentReading
            {
                DocumentTypes = Strings(root, "document_types"),
                PageDate = Str(root, "page_date")
            };
            foreach (var s in Items(root, "sections"))
                reading.Sections.Add(new AiDocumentSection
                {
                    Name = Str(s, "name"),
                    Columns = Items(s, "columns").Select(c => new AiDocumentColumn(Str(c, "header"), DocumentRoles.Normalize(Str(c, "role")))).ToList()
                });
            foreach (var o in Items(root, "orders"))
                reading.Orders.Add(Fill(o, new AiDocumentOrder
                {
                    CustomerName = Str(o, "customer_name"), Phone = Str(o, "phone"), City = Str(o, "city"), Status = Str(o, "status"), Date = Str(o, "date"),
                    TotalAmount = Str(o, "total_amount"), AdvancePaid = Str(o, "advance_paid"), BalanceDue = Str(o, "balance_due"),
                    Items = Items(o, "items").Select(i => new AiDocumentItem { Name = Str(i, "name"), Qty = Str(i, "qty"), UnitPrice = Str(i, "unit_price"), Total = Str(i, "total") }).ToList()
                }));
            foreach (var c in Items(root, "customers"))
                reading.Customers.Add(Fill(c, new AiDocumentCustomer
                {
                    Name = Str(c, "name"), Phone = Str(c, "phone"), City = Str(c, "city"), Address = Str(c, "address"), OpeningBalance = Str(c, "opening_balance")
                }));
            foreach (var p in Items(root, "products"))
                reading.Products.Add(Fill(p, new AiDocumentProduct
                {
                    Name = Str(p, "name"), SellingPrice = Str(p, "selling_price"), CostPrice = Str(p, "cost_price"), AltPrice = Str(p, "alt_price"),
                    Stock = Str(p, "stock"), Category = Str(p, "category"), Size = Str(p, "size"), Color = Str(p, "color")
                }));
            foreach (var e in Items(root, "ledger_entries"))
                reading.LedgerEntries.Add(Fill(e, new AiDocumentLedgerEntry
                {
                    EntryType = Str(e, "entry_type"), Description = Str(e, "description"), PrimaryAmount = Str(e, "primary_amount"),
                    SecondaryAmount = Str(e, "secondary_amount"), Date = Str(e, "date")
                }));
            return reading;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Row fields are shared by every entity: where it was read and how sure the reader is.
    private static T Fill<T>(JsonElement el, T row) where T : AiDocumentRow
    {
        row.Section = Str(el, "section");
        row.Row = el.TryGetProperty("row", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out var n) ? n : null;
        row.Confidence = el.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDouble(out var cv) && cv is >= 0 and <= 1 ? cv : 1;
        return row;
    }

    private static IEnumerable<JsonElement> Items(JsonElement el, string name) =>
        el.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object)
            : Enumerable.Empty<JsonElement>();

    private static List<string> Strings(JsonElement el, string name) =>
        el.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).ToList()
            : new List<string>();

    // Amounts and phones may come back as numbers; both are kept as text for the consolidator to normalise.
    private static string? Str(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(v.GetString()) ? null : v.GetString()!.Trim(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null
        };
    }

    // Section, row and confidence, then the entity's own fields. Built fresh each time: a JSON node can have only one parent.
    private static JsonObject Row(JsonObject fields)
    {
        var all = new JsonObject
        {
            ["section"] = NullableString(),
            ["row"] = new JsonObject { ["type"] = new JsonArray { "integer", "null" } },
            ["confidence"] = new JsonObject { ["type"] = "number" }
        };
        foreach (var (k, v) in fields.ToList()) { fields.Remove(k); all[k] = v; }
        return Strict(all);
    }

    private static JsonObject ArrayOf(JsonObject items) => new() { ["type"] = "array", ["items"] = items };

    private static JsonObject StringArray() => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } };

    private static JsonObject NullableString() => new() { ["type"] = new JsonArray { "string", "null" } };

    // Strict structured outputs: every property is required and no extra keys are allowed.
    private static JsonObject Strict(JsonObject properties) => new()
    {
        ["type"] = "object",
        ["properties"] = properties,
        ["required"] = new JsonArray(properties.Select(p => (JsonNode?)JsonValue.Create(p.Key)).ToArray()),
        ["additionalProperties"] = false
    };
}

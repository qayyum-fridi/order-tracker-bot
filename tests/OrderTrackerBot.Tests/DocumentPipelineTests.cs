using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Vision;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

public class DocumentPipelineTests
{
    [Theory]
    [InlineData("40/-", "40")]
    [InlineData("۱۲۰/-", "120")]
    [InlineData("Rs 1,550/-", "1550")]
    [InlineData("7/-", "7")]          // the "/" is a suffix, never a digit
    [InlineData("1,550", "1550")]
    [InlineData("250/=", "250")]
    [InlineData("روپے 300", "300")]
    public void Amount_strips_suffixes_and_maps_urdu_digits(string raw, string expected) =>
        Assert.Equal(expected, DocumentNormalizer.Amount(raw)?.ToString());

    [Theory]
    [InlineData("40 / 120")]        // two numbers in one cell is not one amount
    [InlineData("30/11/26")]        // a date is not an amount
    [InlineData("[ghair wazeh]")]
    [InlineData("")]
    public void Amount_returns_null_when_not_one_amount(string raw) =>
        Assert.Null(DocumentNormalizer.Amount(raw));

    [Theory]
    [InlineData("+92 300-1234567", "03001234567")]
    [InlineData("0300 1234567", "03001234567")]
    [InlineData("923001234567", "03001234567")]
    [InlineData("3001234567", "03001234567")]
    [InlineData("۰۳۰۰۱۲۳۴۵۶۷", "03001234567")]
    [InlineData("12345", null)]
    public void Phone_normalises_pakistani_mobiles(string raw, string? expected) =>
        Assert.Equal(expected, DocumentNormalizer.Phone(raw));

    // Two-column income / expense page: each row keeps its own section and row; the second number is never added in.
    private const string LedgerJson = """
    {
      "document_types": ["ledger_income_expense"],
      "page_date": "30/11/26",
      "sections": [
        { "name": "aamdan", "columns": [ { "header": "تفصیل آمدن", "role": "description" }, { "header": "رقم", "role": "amount" } ] },
        { "name": "kharch", "columns": [ { "header": "تفصیل خرچ", "role": "description" }, { "header": "رقم", "role": "amount" }, { "header": null, "role": "unknown" } ] }
      ],
      "orders": [], "customers": [], "products": [],
      "ledger_entries": [
        { "section": "aamdan", "row": 1, "entry_type": "income", "description": "کرایہ", "primary_amount": "1,550/-", "secondary_amount": "40/-", "date": null, "confidence": 0.9 },
        { "section": "aamdan", "row": 2, "entry_type": "income", "description": "چائے", "primary_amount": "130/-", "secondary_amount": null, "date": null, "confidence": 0.9 },
        { "section": "kharch", "row": 1, "entry_type": "expense", "description": "آئل", "primary_amount": "7/-", "secondary_amount": "2", "date": null, "confidence": 0.8 },
        { "section": "kharch", "row": 2, "entry_type": "expense", "description": "[ghair wazeh]", "primary_amount": "250/-", "secondary_amount": null, "date": null, "confidence": 0.3 },
        { "section": "kharch", "row": 3, "entry_type": "expense", "description": "پائپ", "primary_amount": "40 / 120", "secondary_amount": null, "date": null, "confidence": 0.9 }
      ]
    }
    """;

    [Fact]
    public void Ledger_keeps_rows_bound_and_adds_only_the_primary_amount()
    {
        var reading = DocumentReadContract.Parse(LedgerJson)!;
        var plan = DocumentConsolidator.Consolidate(reading, Array.Empty<ExistingProduct>());

        Assert.Equal("30/11/26", plan.Date);
        Assert.Equal(2, plan.Ledger.Count(l => l.Income));
        Assert.Equal(1680m, plan.Ledger.Where(l => l.Income).Sum(l => l.Amount ?? 0));    // 1550 + 130, not 1590
        Assert.Equal(7m, plan.Ledger.Single(l => !l.Income && l.Description == "آئل").Amount); // "/" never read as 1 or 7 digits
        Assert.Equal(250m, plan.Ledger.Single(l => l.Description == "[ghair wazeh]").Amount);
        Assert.Equal(2, plan.Ledger.Count(l => !l.Income));                    // row 3 has no single amount: not booked
        Assert.Contains(plan.Illegible, x => x.Contains("kharch qatar 2"));     // low confidence row is flagged
        Assert.Contains(plan.Illegible, x => x.Contains("kharch qatar 3"));     // "40 / 120" cannot be one amount
    }

    private const string OrderSheetJson = """
    {
      "document_types": ["order_sheet", "customer_list"],
      "page_date": "02/12/26",
      "sections": [ { "name": "orders", "columns": [ { "header": "Naam", "role": "customer_name" }, { "header": "Phone", "role": "phone" }, { "header": "Cheez", "role": "item_name" }, { "header": "Qty", "role": "quantity" }, { "header": "Rate", "role": "unit_price" } ] } ],
      "orders": [
        { "section": "orders", "row": 1, "customer_name": "Ayesha", "phone": "+92 300-1234567", "city": "Lahore", "items": [ { "name": "Suit", "qty": "2", "unit_price": "1,800/-", "total": null } ], "status": null, "date": null, "confidence": 0.9 },
        { "section": "orders", "row": 2, "customer_name": "ayesha ", "phone": "0300 1234567", "city": null, "items": [ { "name": "Dupatta", "qty": "1", "unit_price": "500", "total": "500/-" } ], "status": null, "date": null, "confidence": 0.9 },
        { "section": "orders", "row": 3, "customer_name": "Bilal", "phone": null, "city": "Karachi", "items": [ { "name": "Chadar", "qty": null, "unit_price": null, "total": "900" } ], "status": "pending", "date": null, "confidence": 0.85 },
        { "section": "orders", "row": 4, "customer_name": null, "phone": null, "city": null, "items": [ { "name": "Jeans", "qty": "1", "unit_price": null, "total": null } ], "status": null, "date": null, "confidence": 0.2 }
      ],
      "customers": [
        { "section": null, "row": null, "name": "Ayesha", "phone": "03001234567", "city": "Lahore", "address": null, "opening_balance": null, "confidence": 0.9 },
        { "section": null, "row": null, "name": "Bilal", "phone": null, "city": "Karachi", "address": "Model Town", "opening_balance": "200/-", "confidence": 0.9 }
      ],
      "products": [], "ledger_entries": []
    }
    """;

    [Fact]
    public void Orders_group_per_customer_and_normalise_phones()
    {
        var plan = DocumentConsolidator.Consolidate(DocumentReadContract.Parse(OrderSheetJson)!, Array.Empty<ExistingProduct>());

        Assert.Equal(2, plan.Orders.Count);                       // Ayesha (both rows merged), Bilal; the row with no name or phone is flagged, not saved
        var ayesha = plan.Orders.Single(o => o.Phone == "03001234567");
        Assert.Equal(2, ayesha.Items.Count);
        Assert.Equal(3600m, ayesha.Items[0].Total);                // qty 2 x 1,800 when no total was written
        Assert.Equal(500m, ayesha.Items[1].Total);
        Assert.Equal(4100m, ayesha.Total);
        Assert.Equal(900m, plan.Orders.Single(o => o.CustomerName == "Bilal").Total);

        Assert.Equal(2, plan.Customers.Count);
        Assert.Equal(200m, plan.Customers.Single(c => c.Name == "Bilal").OpeningBalance);
        Assert.Contains(plan.Illegible, x => x.Contains("naam ya phone nahi padha gaya"));
    }

    private const string PriceListJson = """
    {
      "document_types": ["product_catalog"],
      "page_date": null,
      "sections": [ { "name": "list", "columns": [ { "header": "Cheez", "role": "item_name" }, { "header": "Selling", "role": "selling_price" }, { "header": "Kharid", "role": "cost_price" } ] } ],
      "orders": [], "customers": [], "ledger_entries": [],
      "products": [
        { "section": "list", "row": 1, "name": "Khaddar Chadar", "selling_price": "1,800/-", "cost_price": "1,200", "alt_price": null, "stock": "5", "category": "Chadar", "size": null, "color": null, "confidence": 0.95 },
        { "section": "list", "row": 2, "name": "Wool Shawl", "selling_price": "900", "cost_price": null, "alt_price": null, "stock": null, "category": null, "size": null, "color": "Grey", "confidence": 0.9 },
        { "section": "list", "row": 3, "name": "Silk Scarf", "selling_price": "350", "cost_price": null, "alt_price": null, "stock": null, "category": null, "size": null, "color": null, "confidence": 0.9 },
        { "section": "list", "row": 4, "name": "khaddar  chadar", "selling_price": "1800", "cost_price": null, "alt_price": null, "stock": null, "category": null, "size": null, "color": null, "confidence": 0.9 }
      ]
    }
    """;

    [Fact]
    public void Price_list_flags_update_only_when_existing_price_changes()
    {
        var existing = new[] { new ExistingProduct("Khaddar Chadar", 1500m), new ExistingProduct("Wool Shawl", 900m) };
        var plan = DocumentConsolidator.Consolidate(DocumentReadContract.Parse(PriceListJson)!, existing);

        Assert.Equal(3, plan.Products.Count);                                  // duplicate "khaddar  chadar" merged
        Assert.True(plan.Products.Single(p => p.Name == "Khaddar Chadar").IsUpdate);
        Assert.False(plan.Products.Single(p => p.Name == "Wool Shawl").IsUpdate);   // same price: no (update)
        Assert.True(plan.Products.Single(p => p.Name == "Silk Scarf").IsNew);
        Assert.Equal(1200m, plan.Products.Single(p => p.Name == "Khaddar Chadar").CostPrice);
        Assert.Empty(plan.Questions);
    }

    [Fact]
    public void Two_unlabelled_price_columns_ask_one_question_and_keep_both()
    {
        const string json = """
        {
          "document_types": ["product_catalog"], "page_date": null,
          "sections": [ { "name": null, "columns": [ { "header": null, "role": "item_name" }, { "header": null, "role": "unknown" }, { "header": null, "role": "unknown" } ] } ],
          "orders": [], "customers": [], "ledger_entries": [],
          "products": [
            { "section": null, "row": 1, "name": "Bolt", "selling_price": "40/-", "cost_price": null, "alt_price": "120/-", "stock": null, "category": null, "size": null, "color": null, "confidence": 0.8 },
            { "section": null, "row": 2, "name": "Pipe", "selling_price": "130/-", "cost_price": null, "alt_price": "40/-", "stock": null, "category": null, "size": null, "color": null, "confidence": 0.8 }
          ]
        }
        """;
        var plan = DocumentConsolidator.Consolidate(DocumentReadContract.Parse(json)!, Array.Empty<ExistingProduct>());

        Assert.Single(plan.Questions);
        Assert.Contains("40 aur 120", plan.Questions[0]);
        Assert.Null(plan.Products[0].SellingPrice);                       // neither column is picked per row
        Assert.Equal(new decimal[] { 40, 120 }, plan.Products[0].PriceOptions);
        Assert.Equal(new decimal[] { 130, 40 }, plan.Products[1].PriceOptions);
    }

    [Fact]
    public void Preview_shows_date_once_totals_update_marks_and_confirmation_labels()
    {
        var plan = DocumentConsolidator.Consolidate(DocumentReadContract.Parse(OrderSheetJson)!, Array.Empty<ExistingProduct>());
        var text = DocumentPreviewBuilder.Build(plan);

        Assert.Equal(1, CountOf(text, "📅 Date: 02/12/26"));
        Assert.Contains("📦 Orders: 2 (3 items)", text);
        Assert.Contains("Rs. 5,000", text);
        Assert.Contains("👤 Customers: 2", text);
        Assert.Contains("❓ Ghair wazeh", text);
        Assert.Contains(DocumentPreviewBuilder.SaveLabel, text);
        Assert.Contains(DocumentPreviewBuilder.CancelLabel, text);
        Assert.Contains("YES", text);
        Assert.Contains("NO", text);
    }

    [Fact]
    public void Preview_marks_product_updates_with_old_and_new_price()
    {
        var plan = DocumentConsolidator.Consolidate(DocumentReadContract.Parse(PriceListJson)!, new[] { new ExistingProduct("Khaddar Chadar", 1500m) });
        var text = DocumentPreviewBuilder.Build(plan);

        Assert.Contains("(update: Rs. 1,500 → Rs. 1,800)", text);
        Assert.DoesNotContain("Wool Shawl — Rs. 900 (update", text);
    }

    [Fact]
    public void Parser_rejects_non_object_json_and_accepts_numeric_amounts()
    {
        Assert.Null(DocumentReadContract.Parse("[1,2]"));
        Assert.Null(DocumentReadContract.Parse("{ not json"));

        var reading = DocumentReadContract.Parse("""{"products":[{"section":null,"row":1,"name":"Tea","selling_price":120,"confidence":0.9}]}""")!;
        Assert.Equal("120", reading.Products[0].SellingPrice);
    }

    [Fact]
    public void Schema_requires_every_property_and_forbids_extra_keys()
    {
        var schema = DocumentReadContract.Schema();
        var orders = schema["properties"]!["orders"]!["items"]!;

        Assert.False(orders["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(orders["properties"]!.AsObject().Count, orders["required"]!.AsArray().Count);
    }

    private static int CountOf(string text, string part) => text.Split(part).Length - 1;
}

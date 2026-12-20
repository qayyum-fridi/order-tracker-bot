using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Vision;
using OrderTrackerBot.Infrastructure.Ai;
using OrderTrackerBot.Infrastructure.Media;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>
/// Offline eval of the image pipeline for the real-world angles. Each fixture is what the vision reader returns for a photo;
/// the tests check parse → consolidate → preview. Live model checks need real photos and are not part of the default run.
/// </summary>
public class ImagePipelineEvalTests
{
    private static DocumentPlan Plan(string json) =>
        DocumentConsolidator.Consolidate(DocumentReadContract.Parse(json)!, Array.Empty<ExistingProduct>());

    // ---- Angle 2: digits, currency, shorthand, phones, cities -------------------------------------------------

    [Theory]
    [InlineData("0300-1234567")]
    [InlineData("0300 1234567")]
    [InlineData("+923001234567")]
    [InlineData("923001234567")]
    [InlineData("+92 300 1234567")]
    [InlineData("0092-300-1234567")]
    [InlineData("۰۳۰۰ ۱۲۳۴۵۶۷")]
    public void Phone_variants_normalise_to_one_format(string raw) =>
        Assert.Equal("03001234567", DocumentNormalizer.Phone(raw));

    [Theory]
    [InlineData("1,250/-", 1250)]
    [InlineData("۱۲۰۰/-", 1200)]
    [InlineData("Rs. 1,550", 1550)]
    [InlineData("1250=", 1250)]
    [InlineData("40/-", 40)]
    [InlineData("2.5k", 2500)]
    [InlineData("3 x 450 = 1350", 1350)]
    [InlineData("3 @ 450", 1350)]
    public void Amount_variants_normalise_and_the_slash_is_never_a_digit(string raw, decimal expected) =>
        Assert.Equal(expected, DocumentNormalizer.Amount(raw));

    [Theory]
    [InlineData("12x")]
    [InlineData("abc")]
    public void Unreadable_amount_stays_null(string raw) =>
        Assert.Null(DocumentNormalizer.Amount(raw));

    [Theory]
    [InlineData("lhr", "Lahore")]
    [InlineData("Krachi", "Karachi")]
    [InlineData("فیصل آباد", "Faisalabad")]
    [InlineData("Sargodha", "Sargodha")]
    public void City_spellings_map_to_one_name(string raw, string expected) =>
        Assert.Equal(expected, CityNormalizer.Normalize(raw));

    [Fact]
    public void City_is_found_inside_an_address_and_short_codes_need_a_whole_word()
    {
        Assert.Equal("Lahore", CityNormalizer.FindIn("House 4, Block C, Gulberg, Lhr"));
        Assert.Equal("Karachi", CityNormalizer.FindIn("کراچی، صدر"));
        Assert.Null(CityNormalizer.FindIn("Lahorewala Street"));   // "lahore" must be a whole word
    }

    // ---- Angle 3: consolidation --------------------------------------------------------------------------------

    private const string ThreeLinesOneCustomer = """
    {
      "document_types": ["order_sheet"], "page_date": "02/12/26",
      "sections": [ { "name": null, "columns": [] } ],
      "orders": [
        { "section": null, "row": 12, "customer_name": "Ayesha", "phone": "0300-1234567", "city": "lhr",
          "items": [ { "name": "2 suit red", "qty": "2", "unit_price": "1200", "total": "2400" } ],
          "total_amount": null, "advance_paid": null, "balance_due": null, "status": null, "date": null, "confidence": 0.9 },
        { "section": null, "row": 13, "customer_name": "ayesha ", "phone": "+92 300 1234567", "city": null,
          "items": [ { "name": "dupatta", "qty": "1", "unit_price": "500", "total": "500" } ],
          "total_amount": null, "advance_paid": "1000", "balance_due": null, "status": null, "date": null, "confidence": 0.9 },
        { "section": null, "row": 14, "customer_name": "Ayesha", "phone": null, "city": null,
          "items": [ { "name": "3 x 450", "qty": "3", "unit_price": "450", "total": "1350" } ],
          "total_amount": null, "advance_paid": null, "balance_due": null, "status": null, "date": null, "confidence": 0.9 }
      ],
      "customers": [], "products": [], "ledger_entries": []
    }
    """;

    [Fact]
    public void Three_consecutive_lines_for_one_customer_become_one_order_with_three_items()
    {
        var plan = Plan(ThreeLinesOneCustomer);

        var order = Assert.Single(plan.Orders);
        Assert.Equal(3, order.Items.Count);
        Assert.Equal("03001234567", order.Phone);
        Assert.Equal("Lahore", order.City);
        Assert.Equal(4250m, order.Total);          // 2400 + 500 + 1350
        Assert.Equal(1000m, order.AdvancePaid);
        Assert.Equal(3250m, order.Balance);        // derived: total - advance
        Assert.Equal(1, CountOf(DocumentPreviewBuilder.Build(plan), "📦 Orders: 1 (3 items)"));
    }

    [Fact]
    public void Printed_balance_wins_over_the_derived_one()
    {
        const string json = """
        {"document_types":["order_sheet"],"page_date":null,"sections":[],"customers":[],"products":[],"ledger_entries":[],
         "orders":[{"section":null,"row":1,"customer_name":"Bilal","phone":null,"city":null,
           "items":[{"name":"shawl","qty":"1","unit_price":"2000","total":"2000"}],
           "total_amount":null,"advance_paid":"500","balance_due":"1200","status":null,"date":null,"confidence":0.9}]}
        """;
        Assert.Equal(1200m, Plan(json).Orders[0].Balance);
    }

    [Fact]
    public void Sheet_total_is_used_when_item_totals_are_not_all_readable()
    {
        const string json = """
        {"document_types":["order_sheet"],"page_date":null,"sections":[],"customers":[],"products":[],"ledger_entries":[],
         "orders":[{"section":null,"row":1,"customer_name":"Zara","phone":null,"city":null,
           "items":[{"name":"kurta","qty":null,"unit_price":null,"total":null}],
           "total_amount":"2,900/-","advance_paid":null,"balance_due":null,"status":null,"date":null,"confidence":0.9}]}
        """;
        Assert.Equal(2900m, Plan(json).Orders[0].Total);
    }

    // ---- Angle 2/3: customers ----------------------------------------------------------------------------------

    [Fact]
    public void Customers_get_canonical_phone_city_from_address_and_urdu_opening_balance()
    {
        const string json = """
        {"document_types":["customer_list"],"page_date":null,"sections":[],"orders":[],"products":[],"ledger_entries":[],
         "customers":[
           {"section":null,"row":1,"name":"Sana","phone":"0321 9876543","city":null,"address":"House 4, Block C, Gulberg, Lhr","opening_balance":"۲۵۰۰","confidence":0.9},
           {"section":null,"row":2,"name":"Imran","phone":null,"city":"کراچی","address":"Shop 12, Saddar","opening_balance":null,"confidence":0.9}]}
        """;
        var plan = Plan(json);

        var sana = plan.Customers.Single(c => c.Name == "Sana");
        Assert.Equal("03219876543", sana.Phone);
        Assert.Equal("Lahore", sana.City);
        Assert.Equal(2500m, sana.OpeningBalance);
        Assert.Equal("Karachi", plan.Customers.Single(c => c.Name == "Imran").City);
    }

    // ---- Angle 3: supplier price lists -------------------------------------------------------------------------

    [Fact]
    public void Labelled_cost_and_selling_columns_are_used_without_a_question()
    {
        const string json = """
        {"document_types":["product_catalog"],"page_date":null,"orders":[],"customers":[],"ledger_entries":[],
         "sections":[{"name":"rate list","columns":[{"header":"Cost","role":"cost_price"},{"header":"Sale","role":"selling_price"}]}],
         "products":[
           {"section":"rate list","row":1,"name":"Bolt","selling_price":"120/-","cost_price":"40/-","alt_price":null,"stock":null,"category":null,"size":null,"color":null,"confidence":0.9},
           {"section":"rate list","row":2,"name":"Pipe","selling_price":"130/-","cost_price":"40/-","alt_price":"40/-","stock":null,"category":null,"size":null,"color":null,"confidence":0.9}]}
        """;
        var plan = Plan(json);

        Assert.Empty(plan.Questions);
        Assert.Equal(120m, plan.Products[0].SellingPrice);
        Assert.Equal(40m, plan.Products[0].CostPrice);
        Assert.Empty(plan.Products[0].PriceOptions);
    }

    // ---- Angle 3: ledger ---------------------------------------------------------------------------------------

    [Fact]
    public void Dual_column_urdu_ledger_splits_income_and_expense_per_row_and_never_guesses_a_type()
    {
        const string json = """
        {"document_types":["ledger_income_expense"],"page_date":"۱۵/۱۲/۲۶","orders":[],"customers":[],"products":[],
         "sections":[{"name":"آمدن","columns":[]},{"name":"خرچ","columns":[]}],
         "ledger_entries":[
           {"section":"آمدن","row":1,"entry_type":"income","description":"فروخت سوٹ","primary_amount":"۱۵۰۰/-","secondary_amount":null,"date":null,"confidence":0.9},
           {"section":"آمدن","row":2,"entry_type":"income","description":"وصولی","primary_amount":"2.5k","secondary_amount":null,"date":null,"confidence":0.9},
           {"section":"خرچ","row":1,"entry_type":"expense","description":"بل بجلی","primary_amount":"800","secondary_amount":null,"date":null,"confidence":0.9},
           {"section":"خرچ","row":2,"entry_type":"unknown","description":null,"primary_amount":"300","secondary_amount":null,"date":null,"confidence":0.4}]}
        """;
        var plan = Plan(json);

        Assert.Equal(3, plan.Ledger.Count);
        Assert.Equal(4000m, plan.Ledger.Where(l => l.Income).Sum(l => l.Amount));
        var expense = Assert.Single(plan.Ledger, l => !l.Income);
        Assert.Equal("بل بجلی", expense.Description);
        Assert.Contains(plan.Illegible, line => line.Contains("income ya expense nahi pata"));
    }

    // ---- Angle 1: blur, dark, orientation ----------------------------------------------------------------------

    [Fact]
    public void Sharp_text_like_pattern_passes_the_check()
    {
        var grey = Checker(64, 64);
        Assert.Equal(ImageProblem.None, SkiaImagePreprocessor.Analyse(grey, 64, 64));
    }

    [Fact]
    public void Smeared_flat_page_is_rejected_as_blurry()
    {
        var grey = Enumerable.Repeat((byte)200, 64 * 64).ToArray();
        Assert.Equal(ImageProblem.TooBlurry, SkiaImagePreprocessor.Analyse(grey, 64, 64));
    }

    [Fact]
    public void Underexposed_page_is_rejected_as_too_dark()
    {
        var grey = Enumerable.Repeat((byte)10, 64 * 64).ToArray();
        Assert.Equal(ImageProblem.TooDark, SkiaImagePreprocessor.Analyse(grey, 64, 64));
    }

    // ---- Angle 1/3: prompt contract (the rules the reader is told; live behaviour needs photos) ------------------

    [Fact]
    public void Reader_prompt_covers_the_real_world_photo_and_edit_rules()
    {
        var prompt = DocumentReadContract.SystemPrompt;
        foreach (var rule in new[] { "sideways", "crossed-out", "overwritten", "arrow", "running balances", "2.5k", "[ghair wazeh]", "total_amount", "advance_paid", "balance_due" })
            Assert.Contains(rule, prompt);
    }

    private static byte[] Checker(int w, int h)
    {
        var grey = new byte[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                grey[y * w + x] = ((x / 4 + y / 4) % 2 == 0) ? (byte)0 : (byte)255;
        return grey;
    }

    private static int CountOf(string text, string needle) => text.Split(needle).Length - 1;
}

public class SheetPreviewWiringTests
{
    private const string MixedSheet = """
    {"document_types":["ledger_income_expense","customer_list"],"page_date":null,"sections":[],
     "orders":[{"section":null,"row":1,"customer_name":"Ayesha","phone":"0300-1234567","city":null,"items":[{"name":"suit","qty":"1","unit_price":"1200","total":"1200"}],"total_amount":null,"advance_paid":null,"balance_due":null,"status":null,"date":null,"confidence":0.9}],
     "customers":[{"section":null,"row":1,"name":"Sana","phone":"0321 9876543","city":"Lhr","address":null,"opening_balance":null,"confidence":0.9}],
     "products":[{"section":null,"row":1,"name":"Lawn Suit","selling_price":"3500","cost_price":"2400","alt_price":null,"stock":null,"category":null,"size":null,"color":null,"confidence":0.9}],
     "ledger_entries":[{"section":null,"row":1,"entry_type":"expense","description":"bijli bill","primary_amount":"1,200/-","secondary_amount":null,"date":null,"confidence":0.9},
                       {"section":null,"row":2,"entry_type":"income","description":"wasooli","primary_amount":"500","secondary_amount":null,"date":null,"confidence":0.9}]}
    """;

    [Fact]
    public void Sheet_rows_become_typed_commands_and_orders_and_income_are_previewed_only()
    {
        var sheet = ConversationEngine.PlanSheetSteps(DocumentReadContract.Parse(MixedSheet)!, Array.Empty<ExistingProduct>());

        Assert.NotNull(sheet);
        var steps = string.Join("\n", sheet!.Value.Steps);
        Assert.Contains("customer add Sana, Lahore, 03219876543", steps);
        Assert.Contains("Lawn Suit - 3500, cost 2400", steps);
        Assert.Contains("expense 1200 bijli bill", steps);
        Assert.DoesNotContain("wasooli", steps);
        Assert.Contains("orders 1, income 1", sheet.Value.Preview);
        Assert.Contains(DocumentPreviewBuilder.SaveLabel, sheet.Value.Preview);
    }

    [Fact]
    public void Sheet_with_nothing_savable_is_not_parked()
    {
        const string json = """{"document_types":["unknown"],"page_date":null,"sections":[],"customers":[],"products":[],"orders":[],"ledger_entries":[]}""";
        Assert.Null(ConversationEngine.PlanSheetSteps(DocumentReadContract.Parse(json)!, Array.Empty<ExistingProduct>()));
    }
}

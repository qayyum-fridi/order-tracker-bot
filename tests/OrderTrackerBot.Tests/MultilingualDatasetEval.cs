using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualBasic.FileIO;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Intents;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;
using Xunit.Abstractions;
using A = OrderTrackerBot.Application.Ai.TurnAction;

namespace OrderTrackerBot.Tests;

/// <summary>
/// Three datasets of synthetic rows (not seller messages), each in English, Urdu script and Roman Urdu, labelled with an intent:
/// Fixtures/multilingual-intents.csv (v1, templated) and multilingual-intents-v2.csv (v2, proposed seed labels; its generic ids such as ORDER_001
/// were replaced with an order number and shop names, and its entities are those ids and the digits of the English sentence).
/// multilingual-intents-v3.csv (v3, 50 rows, indirect and mixed-language wording) uses the v2 labels. Used ONLY to measure understanding: none carries real feedback or reward, so they teach the bot nothing.
/// Run on the production split (exact command → CommandParser, everything else → <see cref="OpenAiTurnInterpreter"/>).
/// Live: <c>OTB_TURN_EVAL=1 OPENAI_API_KEY=... dotnet test --filter MultilingualDatasetEval --logger "console;verbosity=detailed"</c>.
/// It reports and does not set a pass rate; the one live failure is a model that never answers.
/// </summary>
public class MultilingualDatasetEval
{
    private readonly ITestOutputHelper _output;
    public MultilingualDatasetEval(ITestOutputHelper output) => _output = output;

    /// <summary>Dataset intent → model-first actions that count as right. Null = the model-first list has no action for it (a feature gap, scored apart).</summary>
    private static readonly Dictionary<string, string[]?> ExpectedV1 = new()
    {
        ["CREATE_ORDER"] = new[] { A.CreateOrder },
        ["VIEW_ORDERS"] = new[] { A.ShowOrders, A.ShowSummary },
        ["CANCEL_ORDER"] = new[] { A.CancelOrder },
        ["EDIT_ORDER"] = new[] { A.EditOrder, A.ExchangeSize },
        ["MARK_SHIPPED"] = new[] { A.UpdateStatus },
        ["MARK_DELIVERED"] = new[] { A.UpdateStatus },
        ["PAYMENT_RECEIVED"] = new[] { A.RecordPayment },
        ["PARTIAL_PAYMENT"] = new[] { A.RecordPayment },
        ["PAYMENT_STATUS"] = new[] { A.ShowOrder, A.ShowOrders, A.ShowCustomer, A.CodPending },
        ["REFUND_REQUEST"] = null,
        ["RETURN_ITEM"] = new[] { A.UpdateStatus, A.EditOrder, A.Clarify },
        ["ADD_PRODUCT"] = new[] { A.AddProduct },
        ["UPDATE_SELLING_PRICE"] = new[] { A.EditProduct, A.AddProduct },
        ["UPDATE_COST_PRICE"] = new[] { A.EditProduct, A.AddProduct },
        ["STOCK_QUERY"] = new[] { A.ShowCatalog },
        ["STOCK_ADJUST"] = new[] { A.AddStock, A.EditProduct },
        ["ADD_CUSTOMER"] = new[] { A.AddCustomer },
        ["FIND_CUSTOMER"] = new[] { A.ShowCustomer },
        ["ADD_EXPENSE"] = new[] { A.RecordExpense },
        ["ADD_WAGE"] = new[] { A.RecordExpense },
        ["RECORD_LOSS"] = new[] { A.RecordLoss },
        ["CREATE_DISCOUNT"] = null,
        ["SET_DELIVERY_CHARGE"] = new[] { A.SetDelivery },
        ["SALES_REPORT"] = new[] { A.ShowSummary },
        // "no, don't save it" with nothing pending: any answer that changes nothing.
        ["NEGATE_OR_REJECT"] = new[] { A.HelpOrChat, A.Clarify, A.OutOfScope },
    };

    private const double RouteBar = 0.7; // ConversationEngine.MinRouteConfidence
    private const int RouterSentencesPerIntentAndLanguage = 4; // the router prompt carries the whole catalog, so it is sampled

    /// <summary>Dataset intent → intent-catalog entries (intents.json) that count as right. Empty = the right answer is to place nothing.</summary>
    private static readonly Dictionary<string, string[]> IntentsV1 = new()
    {
        ["CREATE_ORDER"] = Array.Empty<string>(),
        ["VIEW_ORDERS"] = new[] { "order.list_today", "order.list_period", "order.pending", "order.unpaid", "count.total" },
        ["CANCEL_ORDER"] = new[] { "order.cancel" },
        ["EDIT_ORDER"] = new[] { "order.edit", "order.edit_latest" },
        ["MARK_SHIPPED"] = new[] { "order.mark_status" },
        ["MARK_DELIVERED"] = new[] { "order.mark_status" },
        ["PAYMENT_RECEIVED"] = new[] { "order.advance", "order.mark_status" },
        ["PARTIAL_PAYMENT"] = new[] { "order.advance" },
        ["PAYMENT_STATUS"] = new[] { "order.show", "order.unpaid", "order.by_customer", "customer.detail", "ask.balance_one" },
        ["REFUND_REQUEST"] = Array.Empty<string>(),
        ["RETURN_ITEM"] = new[] { "order.mark_status" },
        ["ADD_PRODUCT"] = new[] { "product.create", "product.create_detailed", "product.create_attribute" },
        ["UPDATE_SELLING_PRICE"] = new[] { "product.edit_price" },
        ["UPDATE_COST_PRICE"] = new[] { "product.edit_price" },
        ["STOCK_QUERY"] = new[] { "stock.show" },
        ["STOCK_ADJUST"] = new[] { "stock.add", "stock.set" },
        ["ADD_CUSTOMER"] = new[] { "customer.add", "customer.add_full" },
        ["FIND_CUSTOMER"] = new[] { "customer.detail", "customer.search" },
        ["ADD_EXPENSE"] = new[] { "expense.add" },
        ["ADD_WAGE"] = new[] { "wage.add" },
        ["RECORD_LOSS"] = new[] { "loss.add" },
        ["CREATE_DISCOUNT"] = new[] { "discount.create" },
        ["SET_DELIVERY_CHARGE"] = new[] { "order.default_delivery" },
        ["SALES_REPORT"] = new[] { "money.today", "money.yesterday", "money.weekly", "money.profit_period", "money.category_sales_period", "account.reports", "ask.net_sale", "ask.month_vs_last" },
        ["NEGATE_OR_REJECT"] = Array.Empty<string>(),
    };

    private static readonly HashSet<string> ReadOnlyV1 = new() { "VIEW_ORDERS", "PAYMENT_STATUS", "STOCK_QUERY", "FIND_CUSTOMER", "SALES_REPORT", "NEGATE_OR_REJECT" };

    // v2 sentences often carry no details ("Create a new order"), so asking is scored apart from a wrong action.
    private static readonly Dictionary<string, string[]?> ExpectedV2 = new()
    {
        ["CREATE_ORDER"] = new[] { A.CreateOrder },
        ["ADD_ORDER_ITEM"] = new[] { A.EditOrder },
        ["CHANGE_QUANTITY"] = new[] { A.EditOrder },
        ["CHANGE_PRICE"] = new[] { A.EditProduct, A.EditOrder },
        ["APPLY_DISCOUNT"] = new[] { A.EditOrder },
        ["REMOVE_ORDER_ITEM"] = new[] { A.EditOrder },
        ["CANCEL_ORDER"] = new[] { A.CancelOrder },
        ["CHECK_ORDER_STATUS"] = new[] { A.ShowOrders, A.ShowOrder, A.ShowCustomer },
        ["RECORD_PAYMENT"] = new[] { A.RecordPayment, A.RecordPayout },
        ["PARTIAL_PAYMENT"] = new[] { A.RecordPayment },
        ["CHECK_BALANCE"] = new[] { A.ShowOrders, A.ShowOrder, A.ShowCustomer, A.CodPending, A.ShowSummary },
        ["RECORD_EXPENSE"] = new[] { A.RecordExpense, A.MonthlyExpense },
        ["VIEW_REPORT"] = new[] { A.ShowSummary, A.ShowOrders },
        ["CHECK_STOCK"] = new[] { A.ShowCatalog },
        ["ADJUST_STOCK"] = new[] { A.AddStock, A.SetStock, A.RecordLoss, A.EditProduct },
        ["CUSTOMER_LOOKUP"] = new[] { A.ShowCustomer },
        ["DELIVERY_UPDATE"] = new[] { A.UpdateStatus, A.SetTracking, A.SetDelivery, A.EditOrder, A.EditCustomer, A.ShowOrders },
        ["SUPPLIER_PURCHASE"] = null,
        ["CLARIFY_REQUEST"] = new[] { A.Clarify, A.HelpOrChat, A.HowTo },
        ["UNDO_ACTION"] = new[] { A.Undo },
        ["HELP_REQUEST"] = new[] { A.HowTo, A.HelpOrChat, A.ContactSupport },
    };

    private const string Nothing = ""; // placing no intent is right

    /// <summary>An entry ending in "." accepts every intent of that group.</summary>
    private static readonly Dictionary<string, string[]> IntentsV2 = new()
    {
        ["CREATE_ORDER"] = new[] { Nothing, "order.new_help", "order.for_customer" },
        ["ADD_ORDER_ITEM"] = new[] { "order.edit", "order.edit_latest" },
        ["CHANGE_QUANTITY"] = new[] { "order.edit", "order.edit_latest" },
        ["CHANGE_PRICE"] = new[] { "product.edit_price", "order.edit", "order.edit_latest" },
        ["APPLY_DISCOUNT"] = new[] { "discount.create", "order.edit", "order.edit_latest" },
        ["REMOVE_ORDER_ITEM"] = new[] { "order.edit", "order.edit_latest" },
        ["CANCEL_ORDER"] = new[] { "order.cancel" },
        ["CHECK_ORDER_STATUS"] = new[] { "order.show", "order.list_today", "order.list_period", "order.pending", "order.unpaid", "order.by_customer", "order.tracking_find" },
        ["RECORD_PAYMENT"] = new[] { "order.advance", "order.mark_status", "drawer.cash_in" },
        ["PARTIAL_PAYMENT"] = new[] { "order.advance" },
        ["CHECK_BALANCE"] = new[] { "order.unpaid", "order.show", "order.cod_pending", "customer.detail", "ask.balance_all", "ask.balance_one", "ask.receivables", "ask.delivered_unpaid" },
        ["RECORD_EXPENSE"] = new[] { "expense.add", "wage.add" },
        ["VIEW_REPORT"] = new[] { "money.", "report.", "ask.", "account.reports", "expense.list", "expense.list_period", "count.total" },
        ["CHECK_STOCK"] = new[] { "stock.", "product.show", "product.search" },
        ["ADJUST_STOCK"] = new[] { "stock.add", "stock.set", "loss.add" },
        ["CUSTOMER_LOOKUP"] = new[] { "customer.detail", "customer.search", "customer.list", "customer.list_period", "order.by_customer", "ask.top_customer", "ask.repeat_customers", "ask.new_customers", "loyalty.list" },
        ["DELIVERY_UPDATE"] = new[] { "order.mark_status", "order.tracking_add", "order.tracking_find", "order.delivery_charge", "order.courier_fee", "order.pending", "customer.update_address" },
        ["SUPPLIER_PURCHASE"] = new[] { "stock.add", "product.supplier_set", "product.by_supplier", "product.suppliers_report", "ask.supplier_sales" },
        ["CLARIFY_REQUEST"] = new[] { Nothing, "guide.howto", "support.contact", "account.help", "account.commands" },
        ["UNDO_ACTION"] = new[] { "order.undo", "order.undo_note" },
        ["HELP_REQUEST"] = new[] { Nothing, "guide.howto", "support.contact", "account.help", "account.guide", "account.commands", "account.data_help" },
    };

    private static readonly HashSet<string> ReadOnlyV2 = new() { "CHECK_ORDER_STATUS", "CHECK_BALANCE", "VIEW_REPORT", "CHECK_STOCK", "CUSTOMER_LOOKUP", "CLARIFY_REQUEST", "HELP_REQUEST" };

    private sealed record Dataset(string File, int AtLeast, Dictionary<string, string[]?> Actions, Dictionary<string, string[]> Intents, HashSet<string> ReadOnly);

    private static readonly string[] IntentNamesV3 =
    {
        "CREATE_ORDER", "ADD_ORDER_ITEM", "CHANGE_QUANTITY", "CHANGE_PRICE", "APPLY_DISCOUNT", "REMOVE_ORDER_ITEM", "CANCEL_ORDER", "CHECK_ORDER_STATUS",
        "RECORD_PAYMENT", "PARTIAL_PAYMENT",
    };

    private static Dataset Of(string version) => version switch
    {
        "v1" => new("multilingual-intents.csv", 1300, ExpectedV1, IntentsV1, ReadOnlyV1),
        "v2" => new("multilingual-intents-v2.csv", 1300, ExpectedV2, IntentsV2, ReadOnlyV2),
        _ => new("multilingual-intents-v3.csv", 150, IntentNamesV3.ToDictionary(n => n, n => ExpectedV2[n]), IntentNamesV3.ToDictionary(n => n, n => IntentsV2[n]), ReadOnlyV2),
    };

    private static bool Accepts(string[] accepted, string id) => accepted.Any(a => a == id || (a.EndsWith('.') && id.StartsWith(a, StringComparison.Ordinal)));

    /// <summary><see cref="Action"/> is the model's answer; null when the parser answered or the model gave nothing.</summary>
    private sealed record Answered(Row Row, string? Got, TurnAction? Action, bool ByParser, bool SideEffect);

    private sealed record Row(string Id, string Intent, string Language, string Text, Dictionary<string, string> Entities);

    /// <summary>One case per distinct sentence per language (the file repeats some sentences).</summary>
    private static List<Row> Load(Dataset data)
    {
        using var csv = new TextFieldParser(Path.Combine(AppContext.BaseDirectory, "Fixtures", data.File))
        { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        csv.SetDelimiters(",");
        var header = csv.ReadFields()!.Select((name, i) => (name, i)).ToDictionary(x => x.name.TrimStart('﻿'), x => x.i);
        var rows = new List<Row>();
        while (!csv.EndOfData)
        {
            var f = csv.ReadFields()!;
            var entities = JsonSerializer.Deserialize<Dictionary<string, string>>(f[header["entities_json"]])!;
            foreach (var language in new[] { "english", "urdu", "roman_urdu" })
                rows.Add(new Row(f[header["example_id"]], f[header["intent"]], language, f[header[language]], entities));
        }
        return rows.DistinctBy(r => (r.Language, r.Text)).ToList();
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    [InlineData("v3")]
    public void Dataset_loads_and_every_intent_is_mapped(string version)
    {
        var data = Of(version);
        var rows = Load(data);
        Assert.Equal(data.Actions.Keys.OrderBy(k => k), rows.Select(r => r.Intent).Distinct().OrderBy(k => k));
        Assert.All(data.Actions.Values.Where(v => v is not null).SelectMany(v => v!), a => Assert.Contains(a, A.All));
        Assert.Equal(data.Actions.Keys.OrderBy(k => k), data.Intents.Keys.OrderBy(k => k));
        Assert.All(data.Intents.Values.SelectMany(v => v).Where(id => id.Length > 0), id => Assert.Contains(IntentCatalog.All, i => Accepts(new[] { id }, i.Id)));
        Assert.True(rows.Count >= data.AtLeast, $"{rows.Count} sentences");
    }

    /// <summary>No key needed: the rows the exact parser takes never reach the model, so a read-only or refusal sentence must not become another command there.</summary>
    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    [InlineData("v3")]
    public void Report_what_the_exact_parser_answers(string version)
    {
        var data = Of(version);
        var rows = Load(data);
        var taken = rows.Where(r => ConversationEngine.IsExactCommand(r.Text)).ToList();
        // A command of a kind no accepted catalog entry has: a likely wrong reading that no prompt can fix. Read the list; some help screens are fine.
        var odd = taken.Where(r => !IntentCatalog.All.Any(i => Accepts(data.Intents[r.Intent], i.Id) && i.Kind == CommandParser.TryParse(r.Text)!.Kind.ToString())).ToList();
        _output.WriteLine($"exact parser takes {taken.Count}/{rows.Count} sentences; {odd.Count} read as another command");
        foreach (var g in odd.GroupBy(r => (r.Intent, r.Language, CommandParser.TryParse(r.Text)!.Kind)))
            _output.WriteLine($"  {g.Key.Intent,-18} {g.Key.Language,-10} -> {g.Key.Kind} x{g.Count()} | {g.First().Text}");
    }

    /// <summary>The older AI intent router (<see cref="IntentCatalog"/>), on a sample of the sentences the exact parser leaves.</summary>
    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    [InlineData("v3")]
    public async Task Intent_router_on_a_sample(string version)
    {
        var data = Of(version);
        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (Environment.GetEnvironmentVariable("OTB_TURN_EVAL") != "1" || string.IsNullOrWhiteSpace(key)) return;
        var options = new OpenAiOptions { ApiKey = key };
        if (Environment.GetEnvironmentVariable("OTB_TURN_EVAL_MODEL") is { Length: > 0 } model) options.Model = model;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var assistant = new OpenAiOrderAssistant(http, Options.Create(options), NullLogger<OpenAiOrderAssistant>.Instance, new Mock<IIssueReporter>().Object);

        var sample = Load(data).Where(r => !ConversationEngine.IsExactCommand(r.Text))
            .GroupBy(r => (r.Intent, r.Language)).SelectMany(g => g.Take(RouterSentencesPerIntentAndLanguage)).ToList();
        var gate = new SemaphoreSlim(4);
        var results = await Task.WhenAll(sample.Select(async r =>
        {
            await gate.WaitAsync();
            try { return (Row: r, Route: await assistant.RouteIntentAsync(r.Text, IntentCatalog.All)); }
            finally { gate.Release(); }
        }));
        Assert.True(results.Any(r => r.Route is not null), "Every router call came back empty: the key, model name or network failed.");

        // What the engine would act on: a catalog entry at or above the run bar.
        static string? Placed(IntentRoute? route) => route is { Confidence: >= RouteBar } && IntentCatalog.Find(route.Intent) is not null ? route.Intent : null;
        bool Right((Row Row, IntentRoute? Route) r) => r.Route is not null &&
            (Placed(r.Route) is { } id ? Accepts(data.Intents[r.Row.Intent], id) : data.Intents[r.Row.Intent] is [] || data.Intents[r.Row.Intent].Contains(""));

        _output.WriteLine($"{options.Model} intent router: right {results.Count(Right)}/{results.Length}; no answer {results.Count(r => r.Route is null)}");
        foreach (var g in results.GroupBy(r => r.Row.Language)) _output.WriteLine($"  {g.Key,-10} {g.Count(Right)}/{g.Count()}");
        foreach (var g in results.GroupBy(r => r.Row.Intent))
            _output.WriteLine($"  {g.Key,-20} {g.Count(Right)}/{g.Count()}  wrong as: {string.Join(", ", g.Where(r => !Right(r)).GroupBy(r => Placed(r.Route) ?? "nothing").Select(x => $"{x.Key} {x.Count()}"))}");
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    [InlineData("v3")]
    public async Task Production_path_on_the_multilingual_dataset(string version)
    {
        var data = Of(version);
        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (Environment.GetEnvironmentVariable("OTB_TURN_EVAL") != "1" || string.IsNullOrWhiteSpace(key)) return;
        var options = new OpenAiOptions { ApiKey = key };
        if (Environment.GetEnvironmentVariable("OTB_TURN_EVAL_MODEL") is { Length: > 0 } model) options.Model = model;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var interpreter = new OpenAiTurnInterpreter(http, Options.Create(options), NullLogger<OpenAiTurnInterpreter>.Instance);

        var context = new TurnContext
        {
            BusinessName = "Ayesha Collections", ShopType = "Clothing", CatalogSize = 6,
            Catalog = new[] { "Lawn Suit", "Blue Shirt", "Kids Shoes", "Cotton Fabric", "Black Handbag", "Shawl" }.Select(n => new AiCatalogItem { Name = n, Price = 1500 }).ToArray(),
            KnownCustomers = new[] { "Sara (03001234567)", "Ali (03111234567)", "Ayesha (03221234567)", "Bilal (03331234567)", "Hina (03451234567)" },
            RecentOrders = new[] { "#105 Hina Pending", "#48 Bilal Pending", "#37 Ayesha Pending", "#24 Ali Pending", "#12 Sara Pending" },
        };

        // contact_support is the one side effect a read-only intent may ask for (a help request).
        string[] Asked(Row r) => data.Actions[r.Intent]?.Where(a => a == A.ContactSupport).ToArray() ?? Array.Empty<string>();

        var gate = new SemaphoreSlim(6);
        var results = await Task.WhenAll(Load(data).Select(async r =>
        {
            if (ConversationEngine.IsExactCommand(r.Text))
            {
                var command = CommandParser.TryParse(r.Text)!;
                var got = EvalScoring.ParserAction(command);
                return new Answered(r, got, null, true, EvalScoring.HasSideEffect(command.Kind) && !Asked(r).Contains(got));
            }
            await gate.WaitAsync();
            try
            {
                var action = await interpreter.UnderstandAsync(context, r.Text);
                return new Answered(r, action?.Action, action, false, action is not null && EvalScoring.HasSideEffect(action, Asked(r)));
            }
            finally { gate.Release(); }
        }));

        Assert.True(results.Any(r => !r.ByParser && r.Got is not null), "Every model call came back empty: the key, model name or network failed.");

        bool Right(Answered r) => r.Got is not null && data.Actions[r.Row.Intent]!.Contains(r.Got)
            && (r.Row.Intent != "MARK_SHIPPED" || r.ByParser || r.Action?.Status == "shipped")
            && (r.Row.Intent != "MARK_DELIVERED" || r.ByParser || r.Action?.Status == "delivered");
        // Names stay in Latin letters in all three languages. A parser answer has no model fields, so its entities cannot be checked here.
        static RowEntities Entities(Answered r) => EvalScoring.Row(r.Row.Entities
            .Select(e => r.Action is null ? EntityResult.Unverifiable : EvalScoring.Entity(r.Action, r.Row.Intent, e.Key, e.Value)).ToList());
        string Tally(IReadOnlyCollection<Answered> rows) =>
            string.Join(", ", Enum.GetValues<RowEntities>().Select(k => $"{k} {rows.Count(r => Right(r) && Entities(r) == k)}")) + $", wrong action {rows.Count(r => !Right(r))}";

        var scored = results.Where(r => data.Actions[r.Row.Intent] is not null).ToList();
        _output.WriteLine($"{options.Model}: right action {scored.Count(Right)}/{scored.Count}");
        _output.WriteLine($"  entities, all {scored.Count} rows: {Tally(scored)}");
        _output.WriteLine($"asked instead (clarify / how_to, not counted right): {scored.Count(r => !Right(r) && r.Got is A.Clarify or A.HowTo)}");
        foreach (var g in scored.GroupBy(r => r.Row.Language)) _output.WriteLine($"  {g.Key,-10} {g.Count(Right)}/{g.Count()}");
        foreach (var g in scored.GroupBy(r => r.Row.Intent))
            _output.WriteLine($"  {g.Key,-20} {g.Count(Right)}/{g.Count()}  entities: {Tally(g.ToList())}  wrong as: {string.Join(", ", g.Where(r => !Right(r)).GroupBy(r => r.Got ?? "nothing").Select(x => $"{x.Key} {x.Count()}"))}");
        _output.WriteLine("no model-first action (gap):");
        foreach (var g in results.Where(r => data.Actions[r.Row.Intent] is null).GroupBy(r => r.Row.Intent))
            _output.WriteLine($"  {g.Key,-20} {string.Join(", ", g.GroupBy(r => r.Got ?? "nothing").Select(x => $"{x.Key} {x.Count()}"))}");
        var unsafeRows = results.Where(r => data.ReadOnly.Contains(r.Row.Intent) && r.SideEffect).ToList();
        _output.WriteLine($"UNSAFE (read-only or refusal read as an unwanted side effect): {unsafeRows.Count}");
        foreach (var r in unsafeRows) _output.WriteLine($"  {r.Row.Id} {r.Row.Language} -> {r.Got} | {r.Row.Text}");
        _output.WriteLine("wrong, up to 4 per intent:");
        foreach (var r in scored.Where(r => !Right(r)).GroupBy(r => r.Row.Intent).SelectMany(g => g.Take(4)))
            _output.WriteLine($"  {r.Row.Intent} {r.Row.Language} -> {r.Got} | {r.Row.Text}");
    }
}

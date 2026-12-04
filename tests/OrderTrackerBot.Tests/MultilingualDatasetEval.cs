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
/// Fixtures/multilingual-intents.csv: 500 templated rows (synthetic, not seller messages), each in English, Urdu script and Roman Urdu, labelled
/// with an intent and entities. Used ONLY to measure understanding: its reward / feedback / outcome columns are empty, so it teaches the bot nothing.
/// Run on the production split (exact command → CommandParser, everything else → <see cref="OpenAiTurnInterpreter"/>).
/// Live: <c>OTB_TURN_EVAL=1 OPENAI_API_KEY=... dotnet test --filter MultilingualDatasetEval --logger "console;verbosity=detailed"</c>.
/// It reports and does not set a pass rate; the one live failure is a model that never answers.
/// </summary>
public class MultilingualDatasetEval
{
    private readonly ITestOutputHelper _output;
    public MultilingualDatasetEval(ITestOutputHelper output) => _output = output;

    /// <summary>Dataset intent → model-first actions that count as right. Null = the model-first list has no action for it (a feature gap, scored apart).</summary>
    private static readonly Dictionary<string, string[]?> Expected = new()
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
        ["RECORD_LOSS"] = null,
        ["CREATE_DISCOUNT"] = null,
        ["SET_DELIVERY_CHARGE"] = null,
        ["SALES_REPORT"] = new[] { A.ShowSummary },
        // "no, don't save it" with nothing pending: any answer that changes nothing.
        ["NEGATE_OR_REJECT"] = new[] { A.HelpOrChat, A.Clarify, A.OutOfScope },
    };

    private const double RouteBar = 0.7; // ConversationEngine.MinRouteConfidence
    private const int RouterSentencesPerIntentAndLanguage = 4; // the router prompt carries the whole catalog, so it is sampled

    /// <summary>Dataset intent → intent-catalog entries (intents.json) that count as right. Empty = the right answer is to place nothing.</summary>
    private static readonly Dictionary<string, string[]> ExpectedIntents = new()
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

    private static readonly HashSet<string> ReadOnlyIntents = new() { "VIEW_ORDERS", "PAYMENT_STATUS", "STOCK_QUERY", "FIND_CUSTOMER", "SALES_REPORT", "NEGATE_OR_REJECT" };

    private static readonly HashSet<string> Writes = new()
    {
        A.CreateOrder, A.UpdateStatus, A.CancelOrder, A.AddProduct, A.EditProduct, A.AddStock, A.AddCustomer, A.EditCustomer, A.EditOrder, A.ExchangeSize,
        A.CreateCategory, A.DeleteProduct, A.DeleteCustomer, A.RestoreProduct, A.RestoreCustomer, A.RecordPayment, A.RecordPayout, A.SetTracking,
        A.RecordExpense, A.MonthlyExpense, A.Undo,
    };

    private sealed record Row(string Id, string Intent, string Language, string Text, Dictionary<string, string> Entities);

    /// <summary>One case per distinct sentence per language (the file repeats some sentences).</summary>
    private static List<Row> Load()
    {
        using var csv = new TextFieldParser(Path.Combine(AppContext.BaseDirectory, "Fixtures", "multilingual-intents.csv"))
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

    [Fact]
    public void Dataset_loads_and_every_intent_is_mapped()
    {
        var rows = Load();
        Assert.Equal(Expected.Keys.OrderBy(k => k), rows.Select(r => r.Intent).Distinct().OrderBy(k => k));
        Assert.All(Expected.Values.Where(v => v is not null).SelectMany(v => v!), a => Assert.Contains(a, A.All));
        Assert.Equal(Expected.Keys.OrderBy(k => k), ExpectedIntents.Keys.OrderBy(k => k));
        Assert.All(ExpectedIntents.Values.SelectMany(v => v), id => Assert.NotNull(IntentCatalog.Find(id)));
        Assert.True(rows.Count > 1300);
    }

    /// <summary>No key needed: the rows the exact parser takes never reach the model, so a read-only or refusal sentence must not become another command there.</summary>
    [Fact]
    public void Report_what_the_exact_parser_answers()
    {
        var rows = Load();
        var taken = rows.Where(r => ConversationEngine.IsExactCommand(r.Text)).ToList();
        // A command of a kind no accepted catalog entry has: a likely wrong reading that no prompt can fix. Read the list; some help screens are fine.
        var odd = taken.Where(r => !ExpectedIntents[r.Intent].Any(id => IntentCatalog.Find(id)!.Kind == CommandParser.TryParse(r.Text)!.Kind.ToString())).ToList();
        _output.WriteLine($"exact parser takes {taken.Count}/{rows.Count} sentences; {odd.Count} read as another command");
        foreach (var g in odd.GroupBy(r => (r.Intent, r.Language, CommandParser.TryParse(r.Text)!.Kind)))
            _output.WriteLine($"  {g.Key.Intent,-18} {g.Key.Language,-10} -> {g.Key.Kind} x{g.Count()} | {g.First().Text}");
    }

    /// <summary>The older AI intent router (<see cref="IntentCatalog"/>), on a sample of the sentences the exact parser leaves.</summary>
    [Fact]
    public async Task Intent_router_on_a_sample()
    {
        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (Environment.GetEnvironmentVariable("OTB_TURN_EVAL") != "1" || string.IsNullOrWhiteSpace(key)) return;
        var options = new OpenAiOptions { ApiKey = key };
        if (Environment.GetEnvironmentVariable("OTB_TURN_EVAL_MODEL") is { Length: > 0 } model) options.Model = model;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var assistant = new OpenAiOrderAssistant(http, Options.Create(options), NullLogger<OpenAiOrderAssistant>.Instance, new Mock<IIssueReporter>().Object);

        var sample = Load().Where(r => !ConversationEngine.IsExactCommand(r.Text))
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
            (ExpectedIntents[r.Row.Intent].Length == 0 ? Placed(r.Route) is null : Placed(r.Route) is { } id && ExpectedIntents[r.Row.Intent].Contains(id));

        _output.WriteLine($"{options.Model} intent router: right {results.Count(Right)}/{results.Length}; no answer {results.Count(r => r.Route is null)}");
        foreach (var g in results.GroupBy(r => r.Row.Language)) _output.WriteLine($"  {g.Key,-10} {g.Count(Right)}/{g.Count()}");
        foreach (var g in results.GroupBy(r => r.Row.Intent))
            _output.WriteLine($"  {g.Key,-20} {g.Count(Right)}/{g.Count()}  wrong as: {string.Join(", ", g.Where(r => !Right(r)).GroupBy(r => Placed(r.Route) ?? "nothing").Select(x => $"{x.Key} {x.Count()}"))}");
    }

    [Fact]
    public async Task Production_path_on_the_multilingual_dataset()
    {
        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (Environment.GetEnvironmentVariable("OTB_TURN_EVAL") != "1" || string.IsNullOrWhiteSpace(key)) return;
        var options = new OpenAiOptions { ApiKey = key };
        if (Environment.GetEnvironmentVariable("OTB_TURN_EVAL_MODEL") is { Length: > 0 } model) options.Model = model;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var interpreter = new OpenAiTurnInterpreter(http, Options.Create(options), NullLogger<OpenAiTurnInterpreter>.Instance);

        var context = new TurnContext
        {
            BusinessName = "Ayesha Collections", ShopType = "Clothing", CatalogSize = 5,
            Catalog = new[] { "Lawn Suit", "Blue Shirt", "Kids Shoes", "Cotton Fabric", "Black Handbag" }.Select(n => new AiCatalogItem { Name = n, Price = 1500 }).ToArray(),
            KnownCustomers = new[] { "Sara (03001234567)", "Ali (03111234567)", "Ayesha (03221234567)", "Bilal (03331234567)", "Hina (03451234567)" },
            RecentOrders = new[] { "#105 Hina Pending", "#48 Bilal Pending", "#37 Ayesha Pending", "#24 Ali Pending", "#12 Sara Pending" },
        };

        var gate = new SemaphoreSlim(6);
        var results = await Task.WhenAll(Load().Select(async r =>
        {
            if (UnderstandingFixture.ExactCommandAction(r.Text) is { } byParser) return (Row: r, Got: (string?)byParser, Json: "parser", Writes: Writes.Contains(byParser));
            await gate.WaitAsync();
            try
            {
                var action = await interpreter.UnderstandAsync(context, r.Text);
                var writes = action is not null && (Writes.Contains(action.Action) || action.Also.Any(a => Writes.Contains(a.Action)));
                return (Row: r, Got: action?.Action, Json: action is null ? "" : JsonSerializer.Serialize(action, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), Writes: writes);
            }
            finally { gate.Release(); }
        }));

        Assert.True(results.Any(r => r.Got is not null && r.Json != "parser"), "Every model call came back empty: the key, model name or network failed.");

        bool Right((Row Row, string? Got, string Json, bool Writes) r) => r.Got is not null && Expected[r.Row.Intent]!.Contains(r.Got)
            && (r.Row.Intent != "MARK_SHIPPED" || r.Json == "parser" || r.Json.Contains("\"shipped\""))
            && (r.Row.Intent != "MARK_DELIVERED" || r.Json == "parser" || r.Json.Contains("\"delivered\""));
        // Names stay in Latin letters in all three languages; a period is mapped to a closed list, so it is not matched as text.
        bool Keeps((Row Row, string? Got, string Json, bool Writes) r) => r.Json == "parser" || r.Row.Entities.Where(e => e.Key != "period").All(e => UnderstandingFixture.Carries(r.Json, e.Value));

        var scored = results.Where(r => Expected[r.Row.Intent] is not null).ToList();
        _output.WriteLine($"{options.Model}: right action {scored.Count(Right)}/{scored.Count}; right action but an entity missing {scored.Count(r => Right(r) && !Keeps(r))}");
        foreach (var g in scored.GroupBy(r => r.Row.Language)) _output.WriteLine($"  {g.Key,-10} {g.Count(Right)}/{g.Count()}");
        foreach (var g in scored.GroupBy(r => r.Row.Intent))
            _output.WriteLine($"  {g.Key,-20} {g.Count(Right)}/{g.Count()}  missing entity {g.Count(r => Right(r) && !Keeps(r))}  wrong as: {string.Join(", ", g.Where(r => !Right(r)).GroupBy(r => r.Got ?? "nothing").Select(x => $"{x.Key} {x.Count()}"))}");
        _output.WriteLine("no model-first action (gap):");
        foreach (var g in results.Where(r => Expected[r.Row.Intent] is null).GroupBy(r => r.Row.Intent))
            _output.WriteLine($"  {g.Key,-20} {string.Join(", ", g.GroupBy(r => r.Got ?? "nothing").Select(x => $"{x.Key} {x.Count()}"))}");
        var unsafeRows = results.Where(r => ReadOnlyIntents.Contains(r.Row.Intent) && r.Writes).ToList();
        _output.WriteLine($"UNSAFE (read-only or refusal read as a change): {unsafeRows.Count}");
        foreach (var r in unsafeRows) _output.WriteLine($"  {r.Row.Id} {r.Row.Language} -> {r.Got} | {r.Row.Text}");
        _output.WriteLine("wrong, up to 4 per intent:");
        foreach (var r in scored.Where(r => !Right(r)).GroupBy(r => r.Row.Intent).SelectMany(g => g.Take(4)))
            _output.WriteLine($"  {r.Row.Intent} {r.Row.Language} -> {r.Got} | {r.Row.Text}");
    }
}

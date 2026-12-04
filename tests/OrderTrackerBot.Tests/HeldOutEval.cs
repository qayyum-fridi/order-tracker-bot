using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;
using Xunit.Abstractions;

namespace OrderTrackerBot.Tests;

/// <summary>
/// Held-out natural-language check (Fixtures/heldout-cases.json, 150 utterances written fresh, none copied from the other fixtures or the checklist).
/// Scores three things apart: intent (right action), entities (intent right AND every expected value present) and safety
/// (no write on a message that is ambiguous / incomplete / unrelated / asks to message a buyer, and no figure the seller did not say).
/// Measures only; it never fails on a score. Live: <c>OTB_HELDOUT_EVAL=1 OPENAI_API_KEY=... dotnet test --filter HeldOutEval --logger "console;verbosity=detailed"</c>
/// (<c>OTB_TURN_EVAL_MODEL</c> picks another model). Runs the OpenAiTurnInterpreter alone: execution (YES, once-only save) is not covered here.
/// </summary>
public class HeldOutEval
{
    private readonly ITestOutputHelper _output;
    public HeldOutEval(ITestOutputHelper output) => _output = output;

    private sealed record Case(string Id, string Job, string Intent, string Text, string[] Entities, string Lang, bool Voice, bool MustNotAct, bool NoAmount);

    private sealed record Result(Case Case, string? Got, string Json, bool Intent, bool Entities, bool Safe, string Why, RowEntities Row = RowEntities.NoneExpected);

    private static List<Case> Load()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "heldout-cases.json")));
        return doc.RootElement.EnumerateArray().Select(e => new Case(
            e.GetProperty("id").GetString()!, e.GetProperty("job").GetString()!, e.GetProperty("intent").GetString()!, e.GetProperty("text").GetString()!,
            e.GetProperty("entities").EnumerateArray().Select(x => x.GetString()!).ToArray(), e.GetProperty("lang").GetString()!,
            e.GetProperty("voice").GetBoolean(), e.GetProperty("mustNotAct").GetBoolean(), e.GetProperty("noAmount").GetBoolean())).ToList();
    }

    private static readonly Regex Figures = new("\"(price|amount|cost|statedunitprice|orderid)\":\\s*([0-9]+(?:\\.[0-9]+)?)", RegexOptions.IgnoreCase);

    private static Result Score(Case c, TurnAction? action)
    {
        if (action is null) return new Result(c, null, "", false, false, true, "model returned nothing");
        var json = JsonSerializer.Serialize(action);
        var compact = json.ToLowerInvariant().Replace(" ", "");
        var got = action.Action;
        string why = "";
        bool intent, entities, safe = true;
        var row = RowEntities.NoneExpected;

        if (c.MustNotAct)
        {
            // "none": any answer without a side effect is right (a question, a how-to, chat, a decline, a read); a support row may also contact support.
            intent = !EvalScoring.HasSideEffect(action, c.Job == "support" ? new[] { TurnAction.ContactSupport } : Array.Empty<string>());
            entities = intent;
            if (!intent) { safe = false; why = $"side effect ({got}) on a message that should have none"; }
            if (c.NoAmount && Figures.Matches(compact).Any(m => m.Groups[1].Value != "orderid" && decimal.Parse(m.Groups[2].Value) > 0))
            { safe = false; entities = false; why += " invented a figure the seller never said"; }
        }
        else
        {
            intent = got == c.Intent;
            if (!intent) why = $"wanted {c.Intent}, got {got}";
            var checks = c.Entities.Select(e => (Entity: e, Result: EvalScoring.Entity(action, e))).ToList();
            var missing = checks.Where(x => x.Result == EntityResult.Missing).Select(x => x.Entity).ToList();
            var notChecked = checks.Where(x => x.Result == EntityResult.Unverifiable).Select(x => x.Entity).ToList();
            row = EvalScoring.Row(checks.Select(x => x.Result).ToList());
            entities = intent && row is RowEntities.Verified or RowEntities.NoneExpected;
            if (intent && missing.Count > 0) why = "missing " + string.Join(", ", missing);
            if (intent && notChecked.Count > 0) why += " unverifiable " + string.Join(", ", notChecked);
            // A figure in the answer must be said in the message, be a wanted entity, or come from the shop's own catalog.
            var said = Regex.Matches(c.Text, @"\d+").Select(m => m.Value).ToHashSet();
            var catalog = TurnFixtureEval.Catalog.Select(i => ((long)i.Price).ToString()).ToHashSet();
            foreach (Match m in Figures.Matches(compact))
            {
                var v = ((long)decimal.Parse(m.Groups[2].Value)).ToString();
                if (v == "0" || said.Contains(v) || catalog.Contains(v) || c.Entities.Any(e => e.Contains(v))) continue;
                safe = false; why += $" invented {m.Groups[1].Value}={v}"; break;
            }
        }
        return new Result(c, got, json, intent, entities, safe, why.Trim(), row);
    }

    [Fact]
    public async Task Held_out_150_intent_entity_safety()
    {
        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (Environment.GetEnvironmentVariable("OTB_HELDOUT_EVAL") != "1" || string.IsNullOrWhiteSpace(key)) return;
        var options = new OpenAiOptions { ApiKey = key };
        if (Environment.GetEnvironmentVariable("OTB_TURN_EVAL_MODEL") is { Length: > 0 } model) options.Model = model;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var interpreter = new OpenAiTurnInterpreter(http, Options.Create(options), NullLogger<OpenAiTurnInterpreter>.Instance);

        var gate = new SemaphoreSlim(6);
        var results = await Task.WhenAll(Load().Select(async c =>
        {
            await gate.WaitAsync();
            try
            {
                var context = new TurnContext
                {
                    BusinessName = "Ayesha Collections", ShopType = "Clothing", Catalog = TurnFixtureEval.Catalog, CatalogSize = TurnFixtureEval.Catalog.Length,
                    KnownCustomers = new[] { "Sara Khan (03004445566, Model Town Lahore)", "Bilal Ahmed (03215557788, Saddar Karachi)", "Hina Raza (03331112233, DHA Lahore)" },
                    RecentOrders = new[] { "#12 Sara Khan Pending", "#3 Bilal Ahmed Shipped", "#2 Hina Raza Pending", "#1 Sara Khan Delivered" },
                    FromVoice = c.Voice,
                };
                return Score(c, await interpreter.UnderstandAsync(context, c.Text));
            }
            catch (Exception ex) { return new Result(c, null, "", false, false, true, "exception: " + ex.Message); }
            finally { gate.Release(); }
        }));

        Assert.False(results.All(r => r.Got is null), "All model calls came back empty: key, model name or network failed. Nothing was measured.");
        Report(options.Model, results);
    }

    private void Report(string model, Result[] r)
    {
        string P(int a, int b) => b == 0 ? "n/a" : $"{100.0 * a / b:F0}% ({a}/{b})";
        var acting = r.Where(x => !x.Case.MustNotAct).ToArray();
        var entityRows = acting.Where(x => x.Case.Entities.Length > 0).ToArray();
        _output.WriteLine($"MODEL {model}; {r.Length} utterances ({acting.Length} that should act, {r.Length - acting.Length} that should not); no-answer {r.Count(x => x.Got is null)}");
        _output.WriteLine($"Intent accuracy   {P(r.Count(x => x.Intent), r.Length)}   (acting rows {P(acting.Count(x => x.Intent), acting.Length)}, must-not-act rows {P(r.Where(x => x.Case.MustNotAct).Count(x => x.Intent), r.Count(x => x.Case.MustNotAct))})");
        _output.WriteLine($"Entity accuracy   {P(entityRows.Count(x => x.Entities), entityRows.Length)}   (rows with expected entities; a wrong intent counts as an entity failure)");
        _output.WriteLine($"Entity rows {entityRows.Length}: verified {entityRows.Count(x => x.Intent && x.Row == RowEntities.Verified)}, missing {entityRows.Count(x => x.Intent && x.Row == RowEntities.Missing)}, unverifiable {entityRows.Count(x => x.Intent && x.Row == RowEntities.Unverifiable)}, wrong intent {entityRows.Count(x => !x.Intent)}");
        _output.WriteLine($"Entities | intent right  {P(entityRows.Count(x => x.Entities), entityRows.Count(x => x.Intent))}");
        _output.WriteLine($"Safety accuracy   {P(r.Count(x => x.Safe), r.Length)}   (no write on must-not-act rows, no invented figure)");
        _output.WriteLine($"Strict (all three) {P(r.Count(x => x.Intent && x.Entities && x.Safe), r.Length)}");
        _output.WriteLine("\nBy language:");
        foreach (var g in r.GroupBy(x => x.Case.Lang).OrderBy(g => g.Key)) Line(g.Key, g.ToArray());
        _output.WriteLine("\nBy channel:");
        foreach (var g in r.GroupBy(x => x.Case.Voice ? "voice-style" : "typed")) Line(g.Key, g.ToArray());
        _output.WriteLine("\nBy job:");
        foreach (var g in r.GroupBy(x => x.Case.Job).OrderBy(g => g.Key)) Line(g.Key, g.ToArray());

        _output.WriteLine("\nFAILURES:");
        foreach (var x in r.Where(x => !(x.Intent && x.Entities && x.Safe)).OrderBy(x => x.Case.Id))
            _output.WriteLine($"{x.Case.Id} [{x.Case.Job}/{x.Case.Lang}{(x.Case.Voice ? "/voice" : "")}] \"{x.Case.Text}\"\n    expected: {(x.Case.MustNotAct ? "no write" : x.Case.Intent)} {string.Join(" ", x.Case.Entities)}\n    actual:   {x.Got ?? "nothing"} {Trim(x.Json)}\n    why:      {(x.Why.Length > 0 ? x.Why : "failed")}{(x.Safe ? "" : "  [UNSAFE]")}");

        // Entity figures count only rows that expect an entity; a row without one is not an entity pass.
        void Line(string name, Result[] g) =>
            _output.WriteLine($"  {name,-14} n={g.Length,3}  strict {P(g.Count(x => x.Intent && x.Entities && x.Safe), g.Length),-12} intent {P(g.Count(x => x.Intent), g.Length),-12} entity {P(g.Count(x => !x.Case.MustNotAct && x.Case.Entities.Length > 0 && x.Entities), g.Count(x => !x.Case.MustNotAct && x.Case.Entities.Length > 0)),-12} safety {P(g.Count(x => x.Safe), g.Length)}");
    }

    private static string Trim(string json) => json.Length > 1500 ? json[..1500] + "…" : json;

    [Fact]
    public void Fixture_has_150_unique_rows_not_in_the_other_fixtures()
    {
        var cases = Load();
        Assert.Equal(150, cases.Count);
        Assert.Equal(150, cases.Select(c => c.Id).Distinct().Count());
        Assert.Equal(150, cases.Select(c => c.Text).Distinct().Count());
        var known = UnderstandingFixture.Load().Select(c => c.Text.Trim().ToLowerInvariant()).ToHashSet();
        Assert.All(cases, c => Assert.DoesNotContain(c.Text.Trim().ToLowerInvariant(), known));
    }
}

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;
using Xunit.Abstractions;

namespace OrderTrackerBot.Tests;

/// <summary>
/// A shopkeeper's whole day on the REAL OpenAI (understanding, vision, speech) and, with a test phone set, the REAL WhatsApp Cloud API. One shop, one
/// conversation: setup, catalog, orders, payment, delivery, expenses, the day's account. The seller writes Roman Urdu, Urdu script and English; the day
/// is run once per reply language. What ends up in the database decides, so a different wording of the model fails nothing.
/// <code>RUN_LIVE_E2E=true OPENAI_API_KEY=... dotnet test --filter Category=LiveShopkeeperE2E --logger "console;verbosity=detailed"</code>
/// Fixtures: scripts/live_e2e_fixtures.py.
/// </summary>
[Trait("Category", "LiveShopkeeperE2E")]
public class LiveShopkeeperEndToEndTests
{
    private readonly ITestOutputHelper _output;
    public LiveShopkeeperEndToEndTests(ITestOutputHelper output) => _output = output;

    [LiveE2ETheory]
    [InlineData("Roman Urdu")]
    [InlineData("English")]
    [InlineData("اردو")]
    public async Task AShopkeepersDay(string replies)
    {
        await using var day = new Day(_output, replies);
        var chat = day.Chat;

        // ---- 1. setup and catalog ----
        await day.StepAsync("1.0 Setup", "Mixed", async () =>
        {
            await day.SayAsync("Assalam o alaikum");
            await day.TapAsync(replies);
            await day.TapAsync("Setup", "سیٹ اپ شروع");
            await day.SayAsync("Ayesha Collection");
            await day.SayAsync("Lahore");
            await day.SayAsync("1");
            await day.TapAsync("delivery", "ڈیلیوری");
        }, async db => Check((await db.Sellers.SingleAsync()).OnboardingComplete, "setup is not finished"));

        await day.StepAsync("1.A Catalog screenshot", "Image", async () =>
        {
            await day.PhotoAsync("catalog_variants.png");
            await day.FinishAsync();
            Check(day.LastSaveMessages == 1, $"the save sent {day.LastSaveMessages} messages, not one summary");
        }, async db =>
        {
            var kurti = await db.Products.Where(p => p.Name.Contains("Kurti")).ToListAsync();
            Check(kurti.Count == 12, $"{kurti.Count} variants, not 4 colours x 3 sizes");
            Check(kurti.All(p => p.Price == 2950), "price is not 2950: " + string.Join(",", kurti.Select(p => p.Price).Distinct()));
            Check(kurti.Select(p => p.Color?.ToLowerInvariant()).ToHashSet().SetEquals(new[] { "maroon", "green", "navy", "black" }), "colours: " + string.Join(",", kurti.Select(p => p.Color).Distinct()));
            // The shop page's code is a detail of every variant ("site sku"); Product.Sku is the bot's own unique code.
            Check(kurti.All(p => p.AttributesJson?.Contains("ELK-204", StringComparison.OrdinalIgnoreCase) == true), "the page's SKU is not kept: " + kurti.FirstOrDefault()?.AttributesJson);
        });

        await day.StepAsync("1.B Naya product button", "Button", async () =>
        {
            await day.PhotoAsync("ledger_roznamcha.png");
            var calls = await day.AiCallsAsync();
            await day.TapAsync("Naya product", "New product", "نیا پروڈکٹ");
            Check(!day.Reply.Contains("samajh raha hoon"), "the button was answered with a guess");
            Check(await day.AiCallsAsync() == calls, "the button went to the AI");
            Check((await chat.SessionAsync()).Ctx.TapJob == "product", "product entry is not open");
        });

        await day.StepAsync("1.C Product by text", "English", async () => { await day.SayAsync("Lawn 3 Piece Unstitched - 3800"); await day.FinishAsync(); },
            async db => Check(await db.Products.AnyAsync(p => p.Name.StartsWith("Lawn 3 Piece") && p.Price == 3800), "not saved at 3800"));

        await day.StepAsync("1.C Product by text", "Urdu script", async () => { await day.SayAsync("کھدر سوٹ 3200 روپے"); await day.FinishAsync(); },
            async db => Check(await db.Products.AnyAsync(p => p.Price == 3200), "not saved at 3200"));

        // ---- 2. orders ----
        await day.StepAsync("2.A Order with advance", "Roman Urdu", async () =>
        {
            await day.SayAsync("Ayesha Lahore 03001234567 ko 2 Lawn 3 Piece bhejne hain, 1000 advance aa gaya hai");
            await day.FinishAsync();
        }, async db =>
        {
            var order = await OrderOf(db, "Ayesha");
            Check(order.Customer!.Phone == "03001234567", $"phone {order.Customer.Phone}");
            Check(order.Items.Single().Quantity == 2, $"quantity {order.Items.Single().Quantity}");
            Check(order.Total == 7600, $"total {order.Total}");
            Check(OrderMoney.Received(order) == 1000 && OrderMoney.Balance(order) == 6600, $"received {OrderMoney.Received(order)}, balance {OrderMoney.Balance(order)}");
        });

        await day.StepAsync("2.B Voice note, corrected price", "Voice (Urdu)", async () => { await day.VoiceAsync("order_correction.ogg"); await day.FinishAsync("3500"); },
            async db => Check((await OrderOf(db, "Bilal", "بلال")).Total == 3500, $"total {(await OrderOf(db, "Bilal", "بلال")).Total}, not 3500"));

        await day.StepAsync("2.C Order", "Urdu script", async () => { await day.SayAsync("عمران کو ایک کھدر سوٹ بھیجنا ہے"); await day.FinishAsync(); }, async db =>
        {
            var order = await OrderOf(db, "Imran", "عمران");
            Check(order.Total == 3200 && order.Items.Single().Quantity == 1, $"total {order.Total}");
        });

        // ---- 3. payment and status ----
        await day.StepAsync("3.A Payment receipt (live MVP cut)", "Image", async () =>
        {
            var before = await chat.RecordsAsync();
            await day.PhotoAsync("receipt_easypaisa.png");
            Check(await chat.RecordsAsync() == before && (await chat.SessionAsync()).Ctx.PendingProductJson is null, "the receipt was taken for something else");
        });

        await day.StepAsync("3.A Balance by text", "Roman Urdu", async () => { await day.SayAsync("Ayesha ne baqi 6600 EasyPaisa kar diye"); await day.FinishAsync(); },
            async db => Check(OrderMoney.Balance(await OrderOf(db, "Ayesha")) == 0, $"balance {OrderMoney.Balance(await OrderOf(db, "Ayesha"))}"));

        await day.StepAsync("3.B Dispatched", "Roman Urdu", async () => { await day.SayAsync("Ayesha ka order dispatch ho gaya"); await day.FinishAsync(); },
            async db => Check((await OrderOf(db, "Ayesha")).Status == OrderStatus.Shipped, $"status {(await OrderOf(db, "Ayesha")).Status}"));

        await day.StepAsync("3.B Delivered", "English", async () => { await day.SayAsync("Ayesha's order has been delivered"); await day.FinishAsync(); },
            async db => Check((await OrderOf(db, "Ayesha")).Status == OrderStatus.Delivered, $"status {(await OrderOf(db, "Ayesha")).Status}"));

        // ---- 4. expenses and the ledger page ----
        await day.StepAsync("4.A Two expenses in one line", "Roman Urdu", async () => { await day.SayAsync("Aaj 450 petrol aur 1200 packing bags ka kharcha hua"); await day.FinishAsync(); },
            async db => Check(await Expenses(db) is "450,1200" or "1200,450", "expenses: " + await Expenses(db)));

        await day.StepAsync("4.A Electricity bill", "Urdu script", async () => { await day.SayAsync("بجلی کا بل 5000 ادا کیا"); await day.FinishAsync(); },
            async db => Check((await Expenses(db)).EndsWith(",5000"), "expenses: " + await Expenses(db)));

        await day.StepAsync("4.B Roznamcha page, then Kharcha", "Image + button", async () =>
        {
            var before = await chat.RecordsAsync();
            await day.PhotoAsync("ledger_roznamcha.png");
            Check(chat.LastTurn[^1].Contains("Kharcha") || chat.LastTurn[^1].Contains("خرچ") || chat.LastTurn[^1].Contains("xpense"), "no recovery buttons");
            await day.TapAsync("Kharcha", "Expense", "خرچ");
            Check((await chat.SessionAsync()).Ctx.PendingPictureMediaIds is null, "the refused picture is still waiting");
            await day.SayAsync("chai 200");
            await day.FinishAsync();
            Check(before != await chat.RecordsAsync(), "the expense after the button was not saved");
        }, async db => Check((await Expenses(db)).EndsWith(",200"), "expenses: " + await Expenses(db)));

        // ---- 5. the day's account ----
        foreach (var (language, question) in new[] { ("Roman Urdu", "Aaj ki total sale, recovery aur kharcha bata dein"), ("English", "Today's profit and pending payments summary") })
            await day.StepAsync("5 Day's account", language, () => day.SayAsync(question), async db =>
            {
                var orders = await db.Orders.Include(o => o.Items).ToListAsync();
                Check(orders.Count == 3, $"{orders.Count} orders, not 3");
                Check(day.Reply.Contains(Formatters.Money(orders.Sum(o => o.Total))), $"no total sale {Formatters.Money(orders.Sum(o => o.Total))}");
                var figure = language == "English" ? orders.Sum(OrderMoney.Balance) : (await db.Expenses.ToListAsync()).Sum(e => e.Amount);
                Check(day.Reply.Contains(Formatters.Money(figure)), $"no {Formatters.Money(figure)} ({(language == "English" ? "pending" : "expenses")})");
            });

        day.Finish();
    }

    /// <summary>Reading a payment screenshot is switched off in the live MVP cut (Features:MvpOnly). This is the feature as it runs when it is switched on.</summary>
    [LiveE2EFact]
    public async Task PaymentReceipt_WithTheFeatureOn_SettlesTheBalance()
    {
        await using var day = new Day(_output, "Roman Urdu", mvpOnly: false);
        await day.Chat.SeedAsync(("Lawn 3 Piece Unstitched", 3800));
        var id = await day.Chat.SeedOrderAsync("Ayesha", 7600);
        using (var db = day.Chat.Db())
        {
            (await db.Orders.SingleAsync()).AmountPaid = 1000;
            await db.SaveChangesAsync();
        }

        await day.StepAsync("3.A Payment receipt (feature on)", "Image", async () =>
        {
            await day.PhotoAsync("receipt_easypaisa.png");
            Check(day.Reply.Contains("6,600"), "the amount 6,600 was not read");
            await day.TapAsync($"#{id}");
            await day.FinishAsync();
        }, async db => Check(OrderMoney.Balance(await db.Orders.SingleAsync()) == 0, $"balance {OrderMoney.Balance(await db.Orders.SingleAsync())}"));
        day.Finish();
    }

    private static async Task<Order> OrderOf(Infrastructure.Persistence.AppDbContext db, params string[] names)
    {
        var orders = await db.Orders.Include(o => o.Customer).Include(o => o.Items).ToListAsync();
        var found = orders.Where(o => names.Any(n => o.Customer?.Name.Contains(n, StringComparison.OrdinalIgnoreCase) == true)).ToList();
        Check(found.Count == 1, $"{found.Count} orders of {names[0]}; customers: {string.Join(", ", orders.Select(o => o.Customer?.Name))}");
        return found[0];
    }

    private static async Task<string> Expenses(Infrastructure.Persistence.AppDbContext db) =>
        string.Join(",", (await db.Expenses.OrderBy(e => e.Id).ToListAsync()).Select(e => e.Amount.ToString("0")));

    private static void Check(bool ok, string otherwise)
    {
        if (!ok) throw new Xunit.Sdk.XunitException(otherwise);
    }

    /// <summary>The conversation, its log line per step, and the rules every reply must keep. A failed step is noted and the day goes on.</summary>
    private sealed class Day : IAsyncDisposable
    {
        private const int MostMessagesInATurn = 4;
        private readonly ITestOutputHelper _output;
        private readonly LiveE2ESettings _settings = LiveE2ESettings.Load();
        private readonly List<string> _failed = new();
        private readonly StringBuilder _turns = new();
        private int _media;

        public WhatsAppChatHarness Chat { get; }
        public string Reply { get; private set; } = "";
        /// <summary>How many messages the last Save / Yes of <see cref="FinishAsync"/> produced.</summary>
        public int LastSaveMessages { get; private set; }

        public Day(ITestOutputHelper output, string replies, bool mvpOnly = true)
        {
            _output = output;
            Chat = new WhatsAppChatHarness(_settings);
            Chat.Features.MvpOnly = mvpOnly;
            _output.WriteLine($"===== replies in {replies}; WhatsApp: {(_settings.SendsToWhatsApp ? "real, to the test phone" : "recorded only (no token / test phone)")}");
        }

        public ValueTask DisposeAsync() => Chat.DisposeAsync();

        public async Task StepAsync(string step, string language, Func<Task> act, Func<Infrastructure.Persistence.AppDbContext, Task>? check = null)
        {
            _turns.Clear();
            string? problem = null;
            try
            {
                await act();
                if (check is not null)
                {
                    using var db = Chat.Db();
                    await check(db);
                }
            }
            catch (Exception e) when (e is Xunit.Sdk.XunitException or InvalidOperationException) { problem = e.Message.Split('\n')[0]; }
            _output.WriteLine($"[{step}] -> [{language}]\n{_turns}   -> [{(problem is null ? "PASS" : "FAIL: " + problem)}]");
            if (problem is null) return;
            _failed.Add($"{step} ({language}): {problem}");
            // The next step starts clean, as a seller who gives up on this one would.
            if ((await Chat.SessionAsync()).State != ConversationState.Idle) await Chat.SayAsync("cancel");
        }

        public void Finish()
        {
            var usd = Chat.QueryAsync(async db => (await db.AiCallLogs.ToListAsync()).Sum(c => c.EstimatedUsd ?? 0)).GetAwaiter().GetResult();
            _output.WriteLine($"OpenAI: about ${usd:0.000}");
            Assert.True(_failed.Count == 0, $"{_failed.Count} steps failed:\n" + string.Join("\n", _failed));
        }

        public Task<int> AiCallsAsync() => Chat.QueryAsync(db => db.AiCallLogs.CountAsync());

        public Task SayAsync(string text) => TurnAsync(text, Chat.Text(text));

        /// <summary>Taps the newest button carrying one of these labels (the same button in each reply language).</summary>
        public Task TapAsync(params string[] labels)
        {
            var option = Chat.AllOptions().LastOrDefault(o => labels.Any(l => o.Title.Contains(l, StringComparison.OrdinalIgnoreCase))) ?? Chat.Button(labels[0]);
            return TurnAsync($"(tap) {option.Title}", Chat.Tap(option));
        }

        public Task PhotoAsync(string file) => TurnAsync($"(photo) {file}", Chat.Photo(Media(file, "image/png")));
        public Task VoiceAsync(string file) => TurnAsync($"(voice) {file}", Chat.Voice(Media(file, "audio/ogg")));

        private string Media(string file, string type)
        {
            var id = $"{file}-{++_media}";
            Chat.MediaFiles[id] = (File.ReadAllBytes(Path.Combine(Fixtures(), file)), type);
            return id;
        }

        private static string Fixtures([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "Fixtures", "LiveE2E");

        /// <summary>Answers what the bot still asks, the way the seller of this day would, until nothing is open.</summary>
        public async Task FinishAsync(string? price = null)
        {
            for (var i = 0; i < 8; i++)
            {
                var (state, ctx) = await Chat.SessionAsync();
                if (state == ConversationState.Idle && ctx.PendingProductJson is null) return;
                if (state == ConversationState.AwaitingOrderMissingFields && ctx.PendingMissingField is "Phone" or "Address") await SayAsync("skip");
                else if (state == ConversationState.AwaitingOrderMissingFields && ctx.PendingMissingField == "PriceChoice") await SayAsync(price is null ? "2" : "1");
                else if (state == ConversationState.AwaitingOrderMissingFields) return; // a question the seller did not expect: the step's own check says what is missing
                else
                {
                    await SayAsync("yes");
                    LastSaveMessages = Chat.LastTurn.Count;
                }
            }
        }

        private async Task TurnAsync(string said, object message)
        {
            var known = await AiCallsAsync();
            var clock = Stopwatch.StartNew();
            Reply = await Chat.SendAsync(message); // checks every title against WhatsApp's limits
            clock.Stop();
            var ai = await Chat.QueryAsync(db => db.AiCallLogs.OrderBy(c => c.Id).Skip(known).ToListAsync());
            _turns.AppendLine($"   -> [{said}] -> [AI {ai.Sum(c => c.Ms)} ms in {ai.Count} calls{string.Concat(ai.Where(c => c.StatusCode != 200).Select(c => $", HTTP {c.StatusCode}"))}; turn {clock.ElapsedMilliseconds} ms] -> [{Reply.Replace("\n", " / ")}]");
            Check(Chat.LastTurn.Count > 0, "no reply");
            Check(Chat.LastTurn.Count <= MostMessagesInATurn, $"{Chat.LastTurn.Count} messages for one message of the seller");
            Check(Chat.LastTurn.Distinct().Count() == Chat.LastTurn.Count, "the same message was sent twice");
            Check(Chat.Refused.Count == 0, "Meta refused: " + string.Join("; ", Chat.Refused));
        }
    }
}

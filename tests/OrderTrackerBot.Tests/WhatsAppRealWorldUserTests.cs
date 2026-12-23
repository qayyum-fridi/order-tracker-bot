using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>
/// What real, non-technical sellers do on WhatsApp: double taps, old buttons, three messages in a row, a change of topic, noise, self-corrections and photos
/// without a word. Every message is a Cloud API payload through the whole pipeline (see <see cref="WhatsAppChatHarness"/>), offline.
/// The harness also checks every button and row title of every reply.
/// </summary>
public class WhatsAppRealWorldUserTests
{
    private const string Guess = "Main yeh samajh raha hoon";

    private static AiOrderItemDraft Item(string name, int quantity) => new() { ProductName = name, Quantity = quantity };

    private static TurnAction NewOrder(string? name, string? phone, params AiOrderItemDraft[] items) => new()
    {
        Action = TurnAction.CreateOrder, Orders = { new AiOrderDraft { CustomerName = name, Phone = phone, Items = items.ToList() } },
    };

    private static TurnAction NewProduct(string name, decimal? price = null) => new()
    {
        Action = TurnAction.AddProduct, Products = { new AiNewProduct { Name = name, Price = price } },
    };

    private static TurnAction Expense(string note, decimal amount) => new() { Action = TurnAction.RecordExpense, Value = note, Amount = amount };

    private static async Task<WhatsAppChatHarness> ShopAsync(params (string, decimal)[] products)
    {
        var chat = new WhatsAppChatHarness();
        await chat.SeedAsync(products);
        return chat;
    }

    /// <summary>Sara's order for one lawn suit, waiting for Save.</summary>
    private static async Task OpenDraftAsync(WhatsAppChatHarness chat, string name = "Sara", string phone = "03001234567")
    {
        var text = $"{name} 1 lawn suit {phone}";
        chat.Model[text] = NewOrder(name, phone, Item("Lawn Suit", 1));
        await chat.SayAsync(text);
        var card = await chat.SayAsync("skip"); // the address
        Assert.Contains("✅ Save", card);
    }

    // ---- 1. buttons ----

    [Theory]
    [InlineData("Naya product", "Product add karne")]
    [InlineData("Order mein", "order")]
    [InlineData("Kharcha", "harcha")]
    public async Task PictureButtons_RunTheirJob_NeverAGuess(string button, string expected)
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        chat.Pictures["page"] = new TurnAction { Action = TurnAction.RegisterPage, LedgerRows = 12 };
        await chat.SendPhotoAsync("page");
        var calls = chat.ModelCalls.Count;

        var reply = await chat.TapAsync(button);

        Assert.DoesNotContain(Guess, reply);
        Assert.Contains(expected, reply);
        Assert.Equal(calls, chat.ModelCalls.Count);
    }

    [Fact]
    public async Task AlagProductButton_AddsTheSecondProduct_NeverAGuess()
    {
        await using var chat = await ShopAsync(("Red Kurta", 2000));
        chat.Pictures["kurta"] = NewProduct("Red Kurta", 2400);
        await chat.SendPhotoAsync("kurta");

        var reply = await chat.TapAsync("Alag product");

        Assert.DoesNotContain(Guess, reply);
        Assert.Equal(new[] { 2000m, 2400m }, await chat.QueryAsync(db => db.Products.OrderBy(p => p.Id).Select(p => p.Price).ToArrayAsync()));
    }

    [Fact]
    public async Task SameMessageIdDeliveredTwice_SavesOnce()
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        await OpenDraftAsync(chat);
        var save = chat.Tap(chat.Button("Save"), id: "wamid.retry");

        await Task.WhenAll(chat.PostAsync(save), chat.PostAsync(save));
        await chat.SettleAsync();
        var sent = chat.MessagesSent;
        await chat.SendAsync(save); // Meta retries again, after it was handled

        Assert.Equal(sent, chat.MessagesSent);
        Assert.Equal("1|1|1|0", await chat.RecordsAsync());
    }

    [Fact]
    public async Task SaveTappedTwiceInTwoSeconds_SavesOnce()
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        await OpenDraftAsync(chat);
        var save = chat.Button("Save");

        await chat.PostAsync(chat.Tap(save));
        await chat.PostAsync(chat.Tap(save));
        await chat.SettleAsync();

        Assert.Equal("1|1|1|0", await chat.RecordsAsync());
    }

    [Fact]
    public async Task ProductSaveTappedTwice_AddsOneProduct()
    {
        await using var chat = await ShopAsync();
        chat.Pictures["kurta"] = NewProduct("Red Kurta", 2400);
        await chat.SendPhotoAsync("kurta");
        var save = chat.Button("Yes");

        await chat.PostAsync(chat.Tap(save), chat.Tap(save));
        await chat.SettleAsync();

        Assert.Equal("0|0|1|0", await chat.RecordsAsync());
    }

    [Theory]
    [InlineData("Save")]
    [InlineData("Cancel")]
    public async Task ButtonOfAnOlderCard_TellsTheSeller_AndLeavesTheOpenDraftAlone(string button)
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        await OpenDraftAsync(chat);
        var old = chat.Button(button);
        await chat.TapAsync("Save");
        await OpenDraftAsync(chat, "Hina", "03007654321");
        var before = (await chat.SessionAsync()).Ctx.ToJson();

        var reply = await chat.SendAsync(chat.Tap(old));

        var (state, ctx) = await chat.SessionAsync();
        Assert.False(string.IsNullOrWhiteSpace(reply));
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, state);
        Assert.Equal("Hina", ctx.PendingOrder?.CustomerName);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(SessionContextData.FromJson(before).PendingOrder), System.Text.Json.JsonSerializer.Serialize(ctx.PendingOrder));
        Assert.Equal("1|1|1|0", await chat.RecordsAsync());
    }

    [Fact]
    public async Task LongProductNames_AreOfferedAsAList_NotAsCutButtons()
    {
        await using var chat = await ShopAsync(("Embroidered Lawn Suit Premium", 4500), ("Printed Lawn Suit Premium", 3500));
        chat.Model["Sara 1 lawn suite 03001234567"] = NewOrder("Sara", "03001234567", Item("lawn suite", 1));

        var reply = await chat.SayAsync("Sara 1 lawn suite 03001234567");
        Assert.Contains("Embroidered Lawn Suit Premium", reply);
        Assert.True(chat.Button("Embroidered").IsRow);
        await chat.TapAsync("Embroidered");

        Assert.Equal("Embroidered Lawn Suit Premium", (await chat.SessionAsync()).Ctx.PendingOrder!.Items.Single().ProductName);
    }

    /// <summary>Every fixed button label in the app's code fits a reply button whole. A label with a name in it goes out as a list when it is long (test above).</summary>
    [Fact]
    public void EveryFixedButtonLabelInTheCode_FitsAButton()
    {
        var code = Path.GetFullPath(Path.Combine(Here(), "..", "..", "src", "OrderTrackerBot.Application"));
        var labels = Directory.EnumerateFiles(code, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"SendButtonsMessageAsync\([^;]*?new(?:\[\]|\s+List<string>(?:\(\))?)\s*\{(?<l>[^}]*)\}", RegexOptions.Singleline)
                .SelectMany(m => Regex.Matches(m.Groups["l"].Value, @"(?<!\$)""(?<t>[^""]+)""")).Select(m => m.Groups["t"].Value))
            .Select(t => Regex.IsMatch(t, @"^[a-z-]+(\.[a-z0-9-]+)+$") ? Application.Templates.MessageTemplates.Get(t) : t)
            .Distinct().ToList();

        Assert.True(labels.Count > 15, $"only {labels.Count} labels found: the search no longer matches the code");
        Assert.All(labels, label =>
        {
            var shown = Infrastructure.WhatsApp.TapIcons.Decorate(label, 20);
            Assert.True(shown.Length <= 20 && !shown.Contains('…') && !shown.Contains("..."), $"\"{label}\" is shown as \"{shown}\"");
        });
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

    // ---- 2. messy text, several messages at once ----

    [Fact]
    public async Task OrderInThreeQuickMessages_KeepsEveryField()
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        chat.ModelDelay = TimeSpan.FromMilliseconds(150); // the next message arrives while the last one is still being read
        chat.Model["Sara 03001234567"] = NewOrder("Sara", "03001234567");

        foreach (var text in new[] { "Order likho", "Sara 03001234567", "2 suit 4500" }) await chat.PostAsync(chat.Text(text));
        await chat.SettleAsync();

        var draft = (await chat.SessionAsync()).Ctx.PendingOrder;
        Assert.NotNull(draft);
        Assert.Equal(("Sara", "03001234567"), (draft.CustomerName, draft.Phone));
        Assert.Null(draft.Address);
        var line = Assert.Single(draft.Items);
        Assert.Equal((2, 4500m), (line.Quantity, line.UnitPrice));
        Assert.Equal("0|0|1|0", await chat.RecordsAsync());
    }

    [Fact]
    public async Task QuestionWhileThePhoneIsAsked_IsAnswered_AndIsNotThePhone()
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        chat.Model["Sara 2 lawn suit"] = NewOrder("Sara", null, Item("Lawn Suit", 2));
        chat.Model["Aaj ki sale kitni hui?"] = new TurnAction { Action = TurnAction.ShowSummary, Period = "today" };
        await chat.SayAsync("Sara 2 lawn suit");

        var answer = await chat.SayAsync("Aaj ki sale kitni hui?");
        var (_, ctx) = await chat.SessionAsync();
        Assert.Contains("Kul sale", answer);
        Assert.Null(ctx.PendingOrder!.Phone);
        Assert.Equal("Phone", ctx.PendingMissingField);

        await chat.SayAsync("03001234567");
        Assert.Equal("03001234567", (await chat.SessionAsync()).Ctx.PendingOrder!.Phone);
    }

    [Fact]
    public async Task CancelWhileThePhoneIsAsked_DropsTheDraft()
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        chat.Model["Sara 2 lawn suit"] = NewOrder("Sara", null, Item("Lawn Suit", 2));
        await chat.SayAsync("Sara 2 lawn suit");

        var reply = await chat.SayAsync("Cancel");

        Assert.Contains("cancel kar diya", reply);
        Assert.Null((await chat.SessionAsync()).Ctx.PendingOrder);
        Assert.Equal("0|0|1|0", await chat.RecordsAsync());
    }

    [Theory]
    [InlineData("skip")]
    [InlineData("abhi address nahi hai")]
    public async Task SkipAtTheAddress_IsAccepted_AsTheQuestionSays(string words)
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        chat.Model["Sara 2 lawn suit 03001234567"] = NewOrder("Sara", "03001234567", Item("Lawn Suit", 2));
        chat.Model["skip"] = chat.Model["abhi address nahi hai"] = new TurnAction { Action = TurnAction.SkipField };
        Assert.Contains("skip", await chat.SayAsync("Sara 2 lawn suit 03001234567"));

        Assert.Contains("✅ Save", await chat.SayAsync(words));
        Assert.Null((await chat.SessionAsync()).Ctx.PendingOrder!.Address);
    }

    [Theory]
    [InlineData("Bilal ko 1 khaddar suit, 3500 delivery mila ke", null)]
    [InlineData("بلال کو ایک کھدر سوٹ پینتیس سو لکھیں ڈیلیوری ملا کے", null)]
    [InlineData("Bilal ko 1 khaddar suit 3500, delivery 3500", 3500)]   // said twice: both are meant
    public void OneAmount_IsNotBothPriceAndDelivery(string message, int? delivery)
    {
        var action = NewOrder("Bilal", null, new AiOrderItemDraft { ProductName = "Khaddar Suit", Quantity = 1, StatedUnitPrice = 3500 });
        action.Orders[0].DeliveryCharge = 3500;

        ConversationEngine.DropPriceReadAsDelivery(action, message);

        Assert.Equal(delivery, (int?)action.Orders[0].DeliveryCharge);
    }

    /// <summary>The model may send the delivery words as a second action beside the new order. The order must still be asked and saved, not answered with a how-to.</summary>
    [Theory]
    [InlineData("Bilal ka order likhein, 1 khaddar suit 3500, delivery mila ke", 3500, 3500)]
    [InlineData("Bilal ka order likhein, 1 khaddar suit 3500, delivery mila ke", null, 3500)]
    [InlineData("Bilal ka order likhein, 1 khaddar suit 3500, delivery mila ke", 0, 3500)]
    [InlineData("Bilal ka order likhein, 1 khaddar suit 3500, delivery 250", 250, 3750)]
    public async Task DeliverySentAsASecondAction_BelongsToTheNewOrder(string message, int? charge, int total)
    {
        foreach (var spoken in new[] { false, true })
        {
            await using var chat = await ShopAsync(("Khaddar Suit", 3500));
            var action = NewOrder("Bilal", null, new AiOrderItemDraft { ProductName = "Khaddar Suit", Quantity = 1, StatedUnitPrice = 3500 });
            action.Also.Add(new TurnAction { Action = TurnAction.SetDelivery, Amount = charge });
            chat.Model[message] = action;

            var said = spoken ? await chat.SpeakAsync(message) : await chat.SayAsync(message);
            for (var i = 0; i < 4 && !await chat.QueryAsync(db => db.Orders.AnyAsync()); i++) said += "\n>> " + await chat.SayAsync((await chat.SessionAsync()).Ctx.PendingMissingField is null ? "yes" : "skip");

            Assert.True(await chat.QueryAsync(db => db.Orders.AnyAsync()), said);
            Assert.Equal(total, await chat.QueryAsync(async db => (int)(await db.Orders.SingleAsync()).Total));
        }
    }

    [Theory]
    [InlineData("1 suit 3500 delivery mila ke", false)]
    [InlineData("1 suit 3500, 250 delivery", true)]
    public void PriceWithDeliveryIncluded_IsNoDeliveryCharge(string message, bool found) =>
        Assert.Equal(found, CommandParser.TryFindDeliveryInOrderText(message, out _));

    [Fact]
    public async Task TwoRequestsThatCannotRun_GetOneAnswer()
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        const string text = "Aaj 450 petrol aur 1200 packing bags ka kharcha hua";
        chat.Model[text] = new TurnAction { Action = TurnAction.RecordExpense, Also = { new TurnAction { Action = TurnAction.RecordExpense } } };

        await chat.SayAsync(text);

        Assert.Equal(chat.LastTurn.Distinct().Count(), chat.LastTurn.Count);
    }

    [Fact]
    public async Task SameSummaryReadTwiceByTheModel_IsSentOnce()
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        const string text = "Today's profit and pending payments summary";
        chat.Model[text] = new TurnAction { Action = TurnAction.ShowSummary, Period = "today", Also = { new TurnAction { Action = TurnAction.ShowSummary } } };

        var reply = await chat.SayAsync(text);

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(reply, "Kul sale"));
    }

    [Fact]
    public async Task ProductWithFifteenVariants_IsConfirmedInOneMessage()
    {
        await using var chat = await ShopAsync();
        const string text = "Khaddar Suit 3500, colours red blue green black white, size S M L";
        chat.Model[text] = new TurnAction
        {
            Action = TurnAction.AddProduct,
            Products = { new AiNewProduct { Name = "Khaddar Suit", Price = 3500, Colors = { "red", "blue", "green", "black", "white" }, Sizes = { "S", "M", "L" } } },
        };
        await chat.SayAsync(text);
        var sent = chat.MessagesSent;

        var saved = await chat.TapAsync("Save");

        Assert.Equal(sent + 1, chat.MessagesSent);
        Assert.Contains("Variants (15)", saved);
        Assert.Equal("0|0|15|0", await chat.RecordsAsync());
    }

    // ---- 3. voice ----

    [Theory]
    [InlineData(2800)]
    [InlineData(2500)] // the model kept the amount the seller took back
    public async Task AmountCorrectedInTheSameNote_IsTheLastOne(int modelRead)
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        await OpenDraftAsync(chat);
        const string said = "Total 2500 likhein, nahi sorry 2800 kar dein";
        chat.Model[said] = new TurnAction { Action = TurnAction.EditOrder, OrderEdits = { new AiOrderEdit { Op = "set_price", Item = "Lawn Suit", Price = modelRead } } };

        await chat.SpeakAsync(said);
        await chat.TapAsync("Save");

        Assert.Equal(2800m, await chat.QueryAsync(async db => (await db.Orders.SingleAsync()).Subtotal));
    }

    [Theory]
    [InlineData(2800)]
    [InlineData(2500)]
    public async Task ExpenseCorrectedInTheSameNote_IsTheLastOne(int modelRead)
    {
        await using var chat = await ShopAsync();
        const string said = "petrol ka kharcha total 2500 likhein, nahi sorry 2800 kar dein";
        chat.Model[said] = Expense("petrol", modelRead);

        await chat.SpeakAsync(said);
        await chat.TapAsync("Yes");

        Assert.Equal(2800m, await chat.QueryAsync(async db => (await db.Expenses.SingleAsync()).Amount));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[inaudible]")]
    [InlineData("(background noise) ...")]
    [InlineData("♪♪")]
    public async Task NoteNobodyCouldHear_AsksToRepeat_AndWritesNothing(string transcript)
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        await OpenDraftAsync(chat);
        var (state, before) = await chat.SessionAsync();
        var calls = chat.ModelCalls.Count;

        var reply = await chat.SpeakAsync(transcript);

        var (after, ctx) = await chat.SessionAsync();
        Assert.Contains("dobara", reply);
        Assert.DoesNotContain("AI is waqt", reply);
        Assert.Equal(calls, chat.ModelCalls.Count);
        Assert.Equal((state, before.PendingOrder!.Total), (after, ctx.PendingOrder!.Total));
        Assert.Equal("0|0|1|0", await chat.RecordsAsync());
    }

    private const string AdvanceAndExpense = "1000 mil gaya, aur ek naya kharcha bhi likh lo 300 petrol ka";

    [Theory]
    [InlineData(TurnAction.RecordPayment)]
    [InlineData(TurnAction.ProvideField)]
    public async Task AdvanceAnswerWithAnExpense_PaysTheOrderFirst_ThenTheExpense(string modelRead)
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        var id = await chat.SeedOrderAsync("Sara", 4500);
        chat.Model["Sara ne advance diya"] = new TurnAction { Action = TurnAction.RecordPayment, CustomerName = "Sara" };
        chat.Model[AdvanceAndExpense] = modelRead == TurnAction.RecordPayment
            ? new TurnAction { Action = modelRead, Amount = 1000, Also = { Expense("petrol", 300) } }
            : new TurnAction { Action = modelRead, Value = "1000", Also = { Expense("petrol", 300) } };
        Assert.Contains("kitne paise diye", await chat.SayAsync("Sara ne advance diya"));

        var payment = await chat.SpeakAsync(AdvanceAndExpense);
        Assert.Contains("1,000", payment);
        Assert.Equal(0, await chat.QueryAsync(db => db.Expenses.CountAsync()));

        var expense = await chat.TapAsync("Yes");
        Assert.Contains("petrol", expense);
        Assert.Equal(1000m, await chat.QueryAsync(async db => OrderMoney.Received(await db.Orders.SingleAsync(o => o.Id == id))));

        await chat.TapAsync("Yes");
        Assert.Equal(300m, await chat.QueryAsync(async db => (await db.Expenses.SingleAsync()).Amount));
    }

    [Fact]
    public async Task BareAmountAfterTheAdvanceQuestion_IsThatOrdersPayment()
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        await chat.SeedOrderAsync("Sara", 4500);
        chat.Model["Sara ne advance diya"] = new TurnAction { Action = TurnAction.RecordPayment, CustomerName = "Sara" };
        await chat.SayAsync("Sara ne advance diya");

        var reply = await chat.SayAsync("1000");

        Assert.Contains("1,000", reply);
        Assert.Contains("3,500", reply);
    }

    [Fact]
    public async Task AdvanceAndExpenseWhileADraftIsOpen_ChangesTheDraft_ThenAsksTheExpense()
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        await OpenDraftAsync(chat);
        chat.Model[AdvanceAndExpense] = new TurnAction { Action = TurnAction.RecordPayment, Amount = 1000, Also = { Expense("petrol", 300) } };

        await chat.SpeakAsync(AdvanceAndExpense);
        Assert.Equal(1000m, (await chat.SessionAsync()).Ctx.PendingOrder!.AdvancePaid);
        Assert.Equal("0|0|1|0", await chat.RecordsAsync());

        var saved = await chat.TapAsync("Save");
        Assert.Contains("petrol", saved);
        await chat.TapAsync("Yes");

        Assert.Equal("1|1|1|1", await chat.RecordsAsync());
    }

    // ---- 4. pictures ----

    [Fact]
    public async Task RoznamchaPage_IsRefused_AndNayaProductStartsAtOnce()
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        chat.Pictures["page"] = new TurnAction { Action = TurnAction.RegisterPage, LedgerRows = 12 };

        var refusal = await chat.SendPhotoAsync("page");
        Assert.Contains("Roznamcha", refusal);
        Assert.Contains("[📦 Naya product | 🧾 Order mein | 💸 Kharcha]", refusal);

        var start = await chat.TapAsync("Naya product");
        Assert.Contains("Ab product ki details likhein", start);
        Assert.Null((await chat.SessionAsync()).Ctx.PendingPictureMediaIds);

        await chat.SayAsync("Formal Shirt - 2400");
        await chat.TapAsync("Save");
        Assert.Equal("0|0|2|0", await chat.RecordsAsync());
    }

    /// <summary>Every picture the MVP does not read, in every language, with an older picture still waiting: each button then opens its own job at once.</summary>
    [Theory]
    [InlineData("roman_urdu", "page", "product")]
    [InlineData("roman_urdu", "page", "order")]
    [InlineData("roman_urdu", "page", "expense")]
    [InlineData("roman_urdu", "slip", "product")]
    [InlineData("roman_urdu", "slip", "order")]
    [InlineData("roman_urdu", "slip", "expense")]
    [InlineData("english", "page", "product")]
    [InlineData("english", "slip", "order")]
    [InlineData("english", "slip", "expense")]
    [InlineData("urdu_script", "page", "order")]
    [InlineData("urdu_script", "slip", "product")]
    [InlineData("urdu_script", "slip", "expense")]
    public async Task PictureNotRead_SaysWhatWorks_AndEachButtonOpensItsJob(string language, string picture, string job)
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        await chat.QueryAsync(async db => { (await db.Sellers.SingleAsync()).PreferredLanguage = language; return await db.SaveChangesAsync(); });
        chat.Pictures["page"] = new TurnAction { Action = TurnAction.RegisterPage, LedgerRows = 12 };
        chat.PictureAnalysis["slip"] = Receipt;
        await chat.SendPhotoAsync("blur"); // the bot asks what it is and keeps it

        var refusal = await chat.SendPhotoAsync(picture);

        Assert.StartsWith("🙂", chat.LastTurn.Single());
        Assert.DoesNotContain("🤖", refusal);
        Assert.Null((await chat.SessionAsync()).Ctx.PendingPictureMediaIds);
        var labels = new Dictionary<string, string[]>
        {
            ["roman_urdu"] = new[] { "📦 Naya product", "🧾 Order mein", "💸 Kharcha" },
            ["english"] = new[] { "📦 New product", "🧾 New order", "💸 Expense" },
            ["urdu_script"] = new[] { "📦 نیا پروڈکٹ", "🧾 نیا آرڈر", "💸 خرچہ" },
        }[language];
        Assert.Contains($"[{string.Join(" | ", labels)}]", refusal);

        var index = Array.IndexOf(new[] { "product", "order", "expense" }, job);
        var calls = chat.ModelCalls.Count;
        var opened = await chat.TapAsync(labels[index]);

        Assert.Equal(calls, chat.ModelCalls.Count);
        var asks = new Dictionary<string, string[]>
        {
            ["product"] = new[] { "Ab product ki details", "product details", "پروڈکٹ کی تفصیل" },
            ["order"] = new[] { "order", "آرڈر" },
            ["expense"] = new[] { "kharcha", "expense", "خرچ" },
        }[job];
        Assert.True(asks.Any(w => opened.Contains(w, StringComparison.OrdinalIgnoreCase)), opened);
        Assert.Null((await chat.SessionAsync()).Ctx.ClarificationOptions);
        Assert.Equal("0|0|1|0", await chat.RecordsAsync());
    }

    // ---- several costs in one sentence ----

    /// <summary>However the model reads the sentence (right, merged, one missed, "not clear", or no answer at all), each cost is saved once with its own name and amount.</summary>
    [Theory]
    [InlineData("Aaj 450 petrol aur 1200 packing bags ka kharcha hua", "petrol 450|packing bags 1200")]
    [InlineData("aaj petrol pe 450 aur packing bags pe 1,200 kharcha hua", "petrol 450|packing bags 1200")]
    [InlineData("kharcha: chai 300, rickshaw 800 aur bijli ka bill 3500", "chai 300|rickshaw 800|bijli ka bill 3500")]
    [InlineData("آج 450 پیٹرول اور 1200 پیکنگ بیگ کا خرچہ ہوا", "پیٹرول 450|پیکنگ بیگ 1200")]
    [InlineData("آج ۳۰۰ چائے، ۸۰۰ رکشہ کا خرچہ ہوا", "چائے 300|رکشہ 800")]
    [InlineData("Spent 450 on petrol and 1200 on packing bags today", "petrol 450|packing bags 1200")]
    [InlineData("today I spent Rs 600 on lunch, 250 on tape and 1500 on courier", "lunch 600|tape 250|courier 1500")]
    [InlineData("aaj paanch sau chai aur do hazar petrol ka kharcha hua", "chai 500|petrol 2000")]
    public async Task SeveralCostsInOneSentence_AreEachSavedOnce(string text, string expected)
    {
        var costs = expected.Split('|').Select(c => (Note: c[..c.LastIndexOf(' ')], Amount: decimal.Parse(c[(c.LastIndexOf(' ') + 1)..]))).ToList();
        TurnAction Cost(string note, decimal amount) => new() { Action = TurnAction.RecordExpense, Value = note, Amount = amount };
        var right = Cost(costs[0].Note, costs[0].Amount);
        right.Also.AddRange(costs.Skip(1).Select(c => Cost(c.Note, c.Amount)));
        var readings = new[]
        {
            right, Cost(costs[0].Note, costs[0].Amount), Cost("kharcha", costs.Sum(c => c.Amount)), new TurnAction { Action = TurnAction.Clarify },
            new TurnAction { Action = TurnAction.HelpOrChat }, null,
        };
        foreach (var reading in readings)
        {
            await using var chat = await ShopAsync();
            if (reading is not null) chat.Model[text] = reading;
            await chat.SayAsync(text);
            for (var i = 0; i < costs.Count; i++) await chat.SayAsync("yes");

            var saved = await chat.QueryAsync(db => db.Expenses.OrderBy(e => e.Id).ToListAsync());
            Assert.Equal(costs.Select(c => $"{c.Note} {c.Amount:0} {c.Note.Split(' ')[0]}"), saved.Select(e => $"{e.Note} {e.Amount:0} {e.Category}"));
        }
    }

    [Theory]
    [InlineData("petrol 450 ka kharcha")]                               // one cost: the usual path
    [InlineData("chai aur biscuit 200 ka kharcha")]                     // one amount for two things
    [InlineData("Sara ka order 2 suit 4500 aur kharcha 500 petrol")]    // an order in the sentence
    [InlineData("har mahine 5000 internet aur 15000 kiraya ka kharcha")] // monthly costs
    [InlineData("is hafte petrol 450 aur chai 300 ka kharcha kitna hua?")]
    [InlineData("petrol 450 nahi 500 aur chai 300 ka kharcha")]         // an amount taken back
    [InlineData("Lawn suit 2500 aur kurta 1800")]                       // no word of spending
    public void NotAListOfCosts_IsLeftToTheModel(string text) => Assert.Empty(CompoundExpenses.Read(text));

    [Fact]
    public void AnotherActionOfTheModel_IsNeverReplacedByCosts()
    {
        var order = new TurnAction { Action = TurnAction.CreateOrder };
        Assert.Same(order, CompoundExpenses.Check(order, "Aaj 450 petrol aur 1200 packing bags ka kharcha hua"));
    }

    [Theory]
    [InlineData("Price 2400", false)]
    [InlineData("2400", false)]
    [InlineData("qeemat: 2,400", false)]
    [InlineData("Price 2400", true)]
    public async Task PriceSentAfterAProductPhoto_IsThatProductsPrice(string price, bool spoken)
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        chat.Pictures["kurta"] = NewProduct("Red Kurta");
        await chat.SendPhotoAsync("kurta");

        var card = spoken ? await chat.SpeakAsync(price) : await chat.SayAsync(price);
        Assert.Contains("Red Kurta", card);
        await chat.SayAsync("yes");

        var added = await chat.QueryAsync(db => db.Products.OrderBy(p => p.Id).LastAsync());
        Assert.Equal(("Red Kurta", 2400m), (added.Name, added.Price));
    }

    [Fact]
    public async Task PriceSentAfterAnUnclearPhoto_ReadsThePhotoAsAProductWithThatPrice()
    {
        await using var chat = await ShopAsync(("Lawn Suit", 4500));
        chat.PictureReadings["blur"] = note => new AiPictureReading { Products = { new AiPictureProduct { Name = "Red Kurta", Price = note == "Price 2400" ? 2400 : null } } };
        Assert.Contains("kis kaam ki hai", await chat.SendPhotoAsync("blur"));

        var card = await chat.SayAsync("Price 2400");

        Assert.Contains("Red Kurta", card);
        Assert.Contains("2400", card.Replace(",", ""));
        await chat.SayAsync("yes");
        await chat.TapAsync("Save");
        Assert.Equal(2400m, await chat.QueryAsync(async db => (await db.Products.SingleAsync(p => p.Name == "Red Kurta")).Price));
    }

    private static readonly AiMessageAnalysis Receipt = new() { Intent = "payment_receipt", Receipt = new AiPaymentReceipt { Amount = 4500, Provider = "EasyPaisa" } };

    [Fact]
    public async Task PaymentReceipt_OffersToMarkTheOrderPaid()
    {
        await using var chat = new WhatsAppChatHarness();
        chat.Features.MvpOnly = false;
        await chat.SeedAsync();
        var id = await chat.SeedOrderAsync("Muhammad Abdullah Khan", 4500);
        chat.PictureAnalysis["slip"] = Receipt;

        await chat.SendPhotoAsync("slip");
        Assert.Equal(0, await chat.QueryAsync(db => db.Products.CountAsync()));
        await chat.TapAsync($"Order #{id}");

        Assert.Equal(PaymentStatus.Paid, await chat.QueryAsync(async db => (await db.Orders.SingleAsync()).PaymentStatus));
        Assert.Equal("1|1|0|0", await chat.RecordsAsync());
    }

    /// <summary>The live MVP cut does not read receipts: the seller is told so, and it is never taken for a product.</summary>
    [Fact]
    public async Task PaymentReceipt_UnderTheLiveMvpCut_IsNotAProduct()
    {
        await using var chat = await ShopAsync();
        Assert.True(chat.Features.MvpOnly);
        await chat.SeedOrderAsync("Sara", 4500);
        chat.PictureAnalysis["slip"] = Receipt;

        var reply = await chat.SendPhotoAsync("slip");

        Assert.Contains("raseed", reply);
        Assert.Null((await chat.SessionAsync()).Ctx.PendingProductJson);
        Assert.Equal("1|1|0|0", await chat.RecordsAsync());
    }
}

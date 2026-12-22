using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>The functional bugs of the five-seller MVP audit (F1-F7, F9, F10), each replayed with the sentence that failed there and no AI reachable.</summary>
public class MvpAuditFixTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly List<string> _sent = new();
    private readonly List<string> _rows = new();
    private readonly List<string> _taps = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();

    public MvpAuditFixTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, taps, _) => { _sent.Add(body); _taps.AddRange(taps); }).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, sections, _) =>
            {
                _sent.Add(body);
                _rows.Clear();
                _rows.AddRange(sections.SelectMany(s => s.Rows).Select(r => r.Title));
            }).Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
    }

    public void Dispose() => _dbFactory.Dispose();

    private static FeatureOptions Plain => new() { ShortcutButtons = false, SuggestionButtons = true, ProductConfirmation = true };
    /// <summary>The flags appsettings.json ships with, as far as F7 is concerned.</summary>
    private static FeatureOptions Mvp => new() { ShortcutButtons = false, SuggestionButtons = true, MvpOnly = true, Payouts = true };

    private Task<(AppDbContext Db, ConversationEngine Engine)> StartAsync(ConversationState state = ConversationState.Idle, params Product[] products) =>
        StartWithAsync(Plain, state, products);

    private async Task<(AppDbContext Db, ConversationEngine Engine)> StartWithAsync(FeatureOptions features, ConversationState state, params Product[] products)
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller
        {
            WhatsAppPhoneNumber = Phone, BusinessName = "Ali Store", OnboardingComplete = state == ConversationState.Idle, SalesMode = "delivery",
            Session = new ConversationSession { State = state, ContextJson = new SessionContextData().ToJson() }
        };
        foreach (var product in products) seller.Products.Add(product);
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        return (db, new ConversationEngine(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(), media: _media.Object, features: features));
    }

    private static Product Item(string name, decimal price, string unit = "piece", decimal unitQty = 1, string? size = null, int? stock = null) =>
        new() { Name = name, Price = price, UnitType = unit, UnitQty = unitQty, Size = size, StockQty = stock, IsActive = true };

    private void AssertNoAi() =>
        _ai.Verify(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

    // ---- F1: products are never saved as the city ----

    [Theory]
    [InlineData("Add Sugar 5kg at 900 and Pepsi 1.5L at 220")]
    [InlineData("add sugar and pepsi")]
    [InlineData("Sugar Rs 900")]
    [InlineData("Pepsi 220")]
    [InlineData("chawal ka stock")]
    public async Task Product_text_at_the_city_question_is_not_saved_as_the_city(string text)
    {
        var (db, engine) = await StartAsync(ConversationState.OnboardingOptionalDetails);
        using var _ = db;

        await engine.HandleIncomingMessageAsync(Phone, text, default);

        Assert.Null((await db.Sellers.SingleAsync()).City);
        Assert.Equal(ConversationState.OnboardingOptionalDetails, (await db.Sessions.SingleAsync()).State);
        Assert.Contains("shehar ka naam nahi lagta", _sent[^1]);

        await engine.HandleIncomingMessageAsync(Phone, "Lahore", default);
        Assert.Equal("Lahore", (await db.Sellers.SingleAsync()).City);
    }

    [Theory]
    [InlineData("Lahore, @ayesha.786")]
    [InlineData("Rahim Yar Khan")]
    [InlineData("Attock")]
    [InlineData("لاہور")]
    public void A_real_city_is_accepted(string text) => Assert.False(ConversationEngine.LooksLikeGoodsNotCity(text));

    // ---- F2: a price per unit is a product line ----

    [Theory]
    [InlineData("Sugar - 160 per kg, stock 50", "Sugar", 160, "kg", 50, null)]
    [InlineData("Sugar - 160 per kg, cost 140, stock 50", "Sugar", 160, "kg", 50, 140)]
    [InlineData("Sugar - 160/kg, stock 50", "Sugar", 160, "kg", 50, null)]
    [InlineData("Sugar - Rs.1,160 / kg stock 50", "Sugar", 1160, "kg", 50, null)]
    [InlineData("Milk - 220 per liter, stock 12", "Milk", 220, "liter", 12, null)]
    [InlineData("Eggs - 320 per dozen, stock 9", "Eggs", 320, "dozen", 9, null)]
    [InlineData("Kurta - 1500 per piece, stock 4", "Kurta", 1500, "piece", 4, null)]
    public void A_price_per_unit_is_a_product_line(string text, string name, int price, string unit, int stock, int? cost)
    {
        Assert.True(CommandParser.TryParseProductLine(text, out ProductLine? line));
        Assert.Equal((name, (decimal)price, unit, 1m), (line!.Name, line.Price, line.UnitType, line.UnitQty));
        Assert.Equal(stock, line.Extras!.Stock);
        Assert.Equal(cost, (int?)line.Extras.Cost);
        Assert.NotEqual(CommandKind.Stock, CommandParser.TryParse(text)?.Kind);
    }

    [Fact]
    public void A_price_per_kg_of_a_bigger_pack_is_not_guessed_and_not_a_stock_command()
    {
        const string text = "Atta 10kg - 140 per kg, stock 5";
        Assert.False(CommandParser.TryParseProductLine(text, out ProductLine? _));
        Assert.NotEqual(CommandKind.Stock, CommandParser.TryParse(text)?.Kind);
    }

    [Fact]
    public async Task A_price_per_kg_is_shown_for_save_and_saved_with_its_unit()
    {
        var (db, engine) = await StartAsync();
        using var _ = db;

        await engine.HandleIncomingMessageAsync(Phone, "Sugar - 160 per kg, stock 50", default);
        Assert.Contains("Sugar", _sent[^1]);
        Assert.DoesNotContain("nahi mila", _sent[^1]);
        await engine.HandleIncomingMessageAsync(Phone, "✅ Save", default);

        var saved = await db.Products.SingleAsync();
        Assert.Equal(("Sugar", 160m, "kg", 1m, (int?)50), (saved.Name, saved.Price, saved.UnitType, saved.UnitQty, saved.StockQty));
        AssertNoAi();
    }

    // ---- F3: stock finds a pack however it is spaced ----

    [Theory]
    [InlineData("stock Atta 10kg 30", "Atta", 30)]
    [InlineData("stock atta 10 KG 30", "Atta", 30)]
    [InlineData("stock Atta (10 kg) 30", "Atta", 30)]
    [InlineData("stock Pepsi 1.5L 50", "Pepsi", 50)]
    [InlineData("stock Pepsi 1.5 liter 50", "Pepsi", 50)]
    [InlineData("stock Pepsi 1.5ltr +5", "Pepsi", 12)]
    public async Task Stock_matches_a_pack_with_any_spacing(string text, string name, int expected)
    {
        var (db, engine) = await StartAsync(ConversationState.Idle,
            Item("Atta", 1400, "kg", 10, stock: 7), Item("Atta", 750, "kg", 5, stock: 7), Item("Pepsi", 220, "liter", 1.5m, stock: 7), Item("Pepsi", 90, "ml", 500, stock: 7));
        using var _ = db;

        await engine.HandleIncomingMessageAsync(Phone, text, default);

        var changed = await db.Products.SingleAsync(p => p.StockQty != 7);
        Assert.Equal((name, (int?)expected), (changed.Name, changed.StockQty));
        Assert.True(changed.UnitQty is 10 or 1.5m);
    }

    // ---- F4 / F5: numbers while an order is made by tapping ----

    private Task<(AppDbContext Db, ConversationEngine Engine)> AtProductListAsync(params Product[] products) => AtProductListWithAsync(Plain, products);

    private async Task<(AppDbContext Db, ConversationEngine Engine)> AtProductListWithAsync(FeatureOptions features, params Product[] products)
    {
        var started = await StartWithAsync(features, ConversationState.Idle, products);
        started.Db.Customers.Add(new Customer { SellerId = (await started.Db.Sellers.SingleAsync()).Id, Name = "Hina", Phone = "03331112233", Address = "DHA Lahore" });
        await started.Db.SaveChangesAsync();
        await started.Engine.HandleIncomingMessageAsync(Phone, "order for Hina", default);
        return started;
    }

    private async Task<List<(string Name, int Qty)>> SaveOrderAsync(AppDbContext db, ConversationEngine engine)
    {
        await engine.HandleIncomingMessageAsync(Phone, "✅ Order banayein", default);
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await db.Sessions.SingleAsync()).State);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        return (await db.Orders.Include(o => o.Items).SingleAsync()).Items.Select(i => (i.ProductNameSnapshot, i.Quantity)).ToList();
    }

    [Theory]
    [InlineData("2.5")]
    [InlineData("2.5 kg")]
    [InlineData("0")]
    [InlineData("1200")]
    public async Task A_number_that_cannot_be_a_quantity_keeps_the_cart(string typed)
    {
        var (db, engine) = await AtProductListAsync(Item("Sugar", 160), Item("Chai", 300));
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, _rows.First(r => r.StartsWith("Sugar")), default);
        await engine.HandleIncomingMessageAsync(Phone, "3", default);

        await engine.HandleIncomingMessageAsync(Phone, typed, default);

        Assert.Contains("poore number", _sent[^2]);
        Assert.Contains("3x Sugar", _sent[^1]);
        Assert.Equal(new[] { ("Sugar", 3) }, await SaveOrderAsync(db, engine));
        AssertNoAi();
    }

    [Fact]
    public async Task A_whole_number_written_with_a_decimal_point_is_the_quantity()
    {
        var (db, engine) = await AtProductListAsync(Item("Sugar", 160), Item("Chai", 300));
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, _rows.First(r => r.StartsWith("Sugar")), default);
        await engine.HandleIncomingMessageAsync(Phone, "2.0", default);
        Assert.Equal(new[] { ("Sugar", 2) }, await SaveOrderAsync(db, engine));
    }

    [Fact]
    public async Task A_lone_number_at_the_product_list_picks_that_product()
    {
        var (db, engine) = await AtProductListAsync(Item("Sugar", 160), Item("Chai", 300));
        using var _ = db;

        await engine.HandleIncomingMessageAsync(Phone, "2", default);   // the second product, 1 piece
        Assert.Contains("1x Chai", _sent[^1]);
        await engine.HandleIncomingMessageAsync(Phone, "4", default);   // the cart is shown now: how many
        Assert.Contains("4x Chai", _sent[^1]);
        await engine.HandleIncomingMessageAsync(Phone, "🛍️ Aur product", default);
        await engine.HandleIncomingMessageAsync(Phone, "1", default);   // the list again: the first product

        Assert.Equal(new[] { ("Chai", 4), ("Sugar", 1) }, (await SaveOrderAsync(db, engine)).OrderBy(i => i.Name));
        AssertNoAi();
    }

    [Theory]
    [InlineData("7")]
    [InlineData("1, 7")]
    [InlineData("1x2.5")]
    public async Task A_number_outside_the_product_list_keeps_the_list_open(string typed)
    {
        var (db, engine) = await AtProductListAsync(Item("Sugar", 160), Item("Chai", 300));
        using var _ = db;

        await engine.HandleIncomingMessageAsync(Phone, typed, default);
        Assert.Contains("1 se 2 tak", _sent[^1]);
        await engine.HandleIncomingMessageAsync(Phone, "1x3", default);

        Assert.Equal(new[] { ("Sugar", 3) }, await SaveOrderAsync(db, engine));
        AssertNoAi();
    }

    [Fact]
    public async Task With_one_product_a_lone_number_is_how_many()
    {
        var (db, engine) = await AtProductListAsync(Item("Sugar", 160));
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, "3", default);
        Assert.Equal(new[] { ("Sugar", 3) }, await SaveOrderAsync(db, engine));
    }

    // ---- F6: a size is never shown without its product ----

    [Fact]
    public async Task One_product_in_three_sizes_shows_its_name_on_every_row()
    {
        var (db, _) = await AtProductListAsync(Item("Lawn Suit", 2200, size: "S"), Item("Lawn Suit", 2200, size: "M"), Item("Lawn Suit", 2200, size: "L"));
        using var __ = db;
        Assert.Equal(new[] { "Lawn Suit (S) Rs.2200", "Lawn Suit (M) Rs.2200", "Lawn Suit (L) Rs.2200" }, _rows);
        Assert.Contains("1. Lawn Suit (S) Rs.2200", _sent[^1]);
    }

    [Fact]
    public async Task A_long_name_is_cut_before_its_size_so_every_size_stays_a_row()
    {
        var (db, _) = await AtProductListAsync(Item("Embroidered Lawn Suit", 12200, size: "S"), Item("Embroidered Lawn Suit", 12200, size: "M"));
        using var __ = db;
        Assert.Equal(2, _rows.Count);
        Assert.All(_rows, r => { Assert.StartsWith("Embroider", r); Assert.True(r.Length <= 24, r); });
        Assert.Contains("(S)", _rows[0]);
        Assert.Contains("(M)", _rows[1]);
    }

    [Fact]
    public async Task One_product_in_two_packs_shows_its_name_on_every_row()
    {
        var (db, _) = await AtProductListAsync(Item("Sugar", 780, "kg", 5), Item("Sugar", 160, "kg", 1));
        using var __ = db;
        Assert.All(_rows, r => Assert.StartsWith("Sugar", r));
    }

    // ---- F7: a feature that is off is not offered, and a discount cannot be given ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_list_after_setup_offers_payment_numbers_only_when_payments_are_on(bool payments)
    {
        var features = Mvp;
        features.MvpOnly = !payments;
        features.Payments = payments;
        var (db, engine) = await StartWithAsync(features, ConversationState.OnboardingAddProduct);
        using var _ = db;

        await engine.HandleIncomingMessageAsync(Phone, "skip", default);

        Assert.Contains(_rows, r => r.Contains("Catalog"));
        Assert.Equal(payments, _rows.Contains("💰 Payment number add"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_shop_only_seller_gets_no_walkin_tip_while_walkin_is_off(bool mvpOnly)
    {
        var features = Mvp;
        features.MvpOnly = mvpOnly;
        var (db, engine) = await StartWithAsync(features, ConversationState.Idle);
        using var _ = db;
        (await db.Sellers.SingleAsync()).SalesMode = "counter";
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "Soap - 120", default);

        Assert.Single(await db.Products.ToListAsync());
        Assert.Equal(!mvpOnly, _sent.Any(t => t.Contains("walkin")));
    }

    [Fact]
    public async Task The_command_list_leaves_out_commands_that_are_off()
    {
        var (db, engine) = await StartWithAsync(Mvp, ConversationState.Idle);
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, "commands", default);
        Assert.Equal(4, _sent.Count(t => t.Contains("Basic commands")));
        Assert.DoesNotContain(_sent, t => t.Contains("walkin") || t.Contains("discount") || t.Contains("drawer"));
    }

    [Theory]
    [InlineData("🏷️ Discount 10%")]
    [InlineData("discount 300")]
    public async Task With_discounts_off_none_is_offered_or_applied_to_a_draft(string typed)
    {
        var (db, engine) = await AtProductListWithAsync(Mvp, Item("Lawn Suit", 3500), Item("Stole", 900));
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, "1", default);
        _taps.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "✅ Order banayein", default);
        Assert.Contains("🆓 Free delivery", _taps);
        Assert.DoesNotContain(_taps, t => t.Contains("Discount"));
        Assert.DoesNotContain(_sent, t => t.Contains("discount", StringComparison.OrdinalIgnoreCase));

        await engine.HandleIncomingMessageAsync(Phone, typed, default);
        Assert.Contains(_sent, t => t.Contains("active nahi hai"));
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, (await db.Sessions.SingleAsync()).State);

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        var order = await db.Orders.SingleAsync();
        Assert.Equal((0m, 3500m, (string?)null), (order.DiscountAmount, order.Total, order.DiscountCode));
    }

    [Fact]
    public async Task With_discounts_on_the_tap_still_works()
    {
        var features = Mvp;
        features.Discounts = true;
        var (db, engine) = await AtProductListWithAsync(features, Item("Lawn Suit", 3500), Item("Stole", 900));
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, "1", default);
        await engine.HandleIncomingMessageAsync(Phone, "✅ Order banayein", default);
        Assert.Contains("🏷️ Discount 10%", _taps);
        await engine.HandleIncomingMessageAsync(Phone, "🏷️ Discount 10%", default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(350m, (await db.Orders.SingleAsync()).DiscountAmount);
    }

    [Fact]
    public async Task With_discounts_off_a_saved_category_sale_and_a_saved_order_get_no_discount()
    {
        var (db, engine) = await AtProductListWithAsync(Mvp, Item("Lawn Suit", 3500), Item("Stole", 900));
        using var _ = db;
        foreach (var product in db.Products) product.Category = "Lawn";
        db.Discounts.Add(new Discount { SellerId = (await db.Sellers.SingleAsync()).Id, Code = "EID10", Type = DiscountType.Percent, Value = 10, IsActive = true, Category = "Lawn" });
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "1", default);
        await SaveOrderAsync(db, engine);
        var order = await db.Orders.SingleAsync();
        Assert.Equal((0m, 3500m), (order.DiscountAmount, order.Total));

        await engine.HandleIncomingMessageAsync(Phone, $"edit order {order.Id}", default);
        Assert.DoesNotContain("discount", _sent[^1], StringComparison.OrdinalIgnoreCase);
        await engine.HandleIncomingMessageAsync(Phone, "discount 10%", default);
        await engine.HandleIncomingMessageAsync(Phone, "done", default);
        Assert.Equal((0m, 3500m), await db.Orders.AsNoTracking().Select(o => new ValueTuple<decimal, decimal>(o.DiscountAmount, o.Total)).SingleAsync());
    }

    // ---- F9: a captioned photo while the AI is down ----

    [Theory]
    [InlineData("products")]
    [InlineData("kharcha")]
    [InlineData("order")]
    [InlineData("customer")]
    public async Task A_captioned_photo_with_the_AI_down_says_the_reader_is_down(string caption)
    {
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((new byte[] { 0xFF, 0xD8, 0xFF, 1 }, "image/jpeg"));
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        _ai.Setup(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync((AiPictureReading?)null);
        var (db, engine) = await StartWithAsync(Mvp, ConversationState.Idle);
        using var _ = db;

        await engine.HandleImageMessageAsync(Phone, "media-1", caption, default);

        Assert.Contains(_sent, t => t.Contains("tasveer parhne mein masla"));
        Assert.DoesNotContain(_sent, t => t.Contains("saaf nahi") || t.Contains("Sahi qism"));
    }

    // ---- F10: no Roman Urdu in English or Urdu mode, with no AI to translate it ----

    // Words of the Roman Urdu wording that reached English and Urdu sellers in the audit.
    private static readonly string[] RomanWords =
        { "ka status", "ho gaya", "kar diya", "likhein", "likh dein", "Naya product", "tafseel", "mutabiq", "banayein", "Aur product", "1 aur", "Rozana", "Wapas", "Kharcha", "koi nahi", "Farz k", "Baqi:", "par cash" };

    private void AssertNoRomanUrdu(IEnumerable<string> texts) =>
        Assert.All(texts, t => Assert.DoesNotContain(RomanWords, w => t.Contains(w, StringComparison.OrdinalIgnoreCase)));

    public static IEnumerable<object[]> Languages => new[] { new object[] { Lang.English }, new object[] { Lang.UrduScript } };

    [Theory]
    [MemberData(nameof(Languages))]
    public async Task The_cart_status_catalog_and_quick_bar_are_in_the_sellers_language_and_the_taps_still_work(string language)
    {
        var features = new FeatureOptions { ShortcutButtons = true, SuggestionButtons = true, MvpOnly = true };
        var (db, engine) = await StartWithAsync(features, ConversationState.Idle, Item("Sugar", 160, stock: 50), Item("Pepsi", 120, stock: 50));
        using var _ = db;
        var seller = await db.Sellers.SingleAsync();
        seller.PreferredLanguage = language;
        db.Customers.Add(new Customer { SellerId = seller.Id, Name = "Hina", Phone = "03331112233", Address = "DHA Lahore" });
        await db.SaveChangesAsync();
        string Label(string key) => MessageTranslations.TextsFor(language)[key];

        await engine.HandleIncomingMessageAsync(Phone, "catalog", default);
        await engine.HandleIncomingMessageAsync(Phone, "order for Hina", default);
        await engine.HandleIncomingMessageAsync(Phone, _rows.First(r => r.StartsWith("Pepsi")), default);
        await engine.HandleIncomingMessageAsync(Phone, "2", default);
        Assert.Contains(Label("button.cart.done"), _taps);
        Assert.Contains(Label("button.cart.another"), _taps);
        // The message names the button exactly as it is labelled.
        Assert.Contains(_sent, t => t.Contains('"' + Label("button.cart.done")[2..] + '"'));

        await engine.HandleIncomingMessageAsync(Phone, Label("button.cart.done"), default);
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        var order = await db.Orders.AsNoTracking().Include(o => o.Items).SingleAsync();
        Assert.Equal(("Pepsi", 2), (order.Items.Single().ProductNameSnapshot, order.Items.Single().Quantity));

        await engine.HandleIncomingMessageAsync(Phone, $"mark {order.Id} shipped", default);
        await engine.HandleIncomingMessageAsync(Phone, $"mark {order.Id} delivered", default);
        Assert.Equal(OrderStatus.Delivered, (await db.Orders.AsNoTracking().SingleAsync()).Status);

        AssertNoRomanUrdu(_sent);
        AssertNoRomanUrdu(_taps);
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void The_daily_button_is_translated_and_its_tap_is_understood(string language)
    {
        Assert.True(MessageTranslations.TryTranslate("📋 Rozana", language, out var shown));
        AssertNoRomanUrdu(new[] { shown });
        Assert.True(MessageTranslations.TryRestoreButton(shown, language, out var label));
        Assert.Equal("📋 Rozana", label);
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void Every_engine_button_label_fits_and_leads_back_to_its_command(string language)
    {
        foreach (var (key, roman) in MessageTemplates.All.Where(p => p.Key.StartsWith("button.", StringComparison.Ordinal)))
        {
            var source = roman.Replace("{0}", "Rs.200");
            Assert.True(MessageTranslations.TryTranslate(source, language, out var shown), key);
            Assert.True(shown.Length <= 20, $"{key}: {shown}");
            Assert.True(MessageTranslations.TryRestoreButton(shown, language, out var back), key);
            Assert.Equal(source, back);
        }
    }

    /// <summary>The label templates are only useful while they equal the labels the engine sends.</summary>
    [Fact]
    public void The_button_templates_equal_the_labels_in_the_code()
    {
        Assert.Equal(ConversationEngine.CartDone, MessageTemplates.Get("button.cart.done"));
        Assert.Equal(ConversationEngine.CartAnotherProduct, MessageTemplates.Get("button.cart.another"));
        Assert.Equal(ConversationEngine.RepeatLastOrder, MessageTemplates.Get("button.order.repeat"));
    }

    [Fact]
    public void Text_between_known_templates_is_kept_exactly_and_reported_as_incomplete()
    {
        var text = "1. Lawn Suit - Rs.3,500" + "\n" + MessageTemplates.Get("order-flow.undo.hint");

        var result = MessageTranslations.TranslateKnownParts(text, Lang.English, out var complete);

        Assert.False(complete);
        Assert.Equal("1. Lawn Suit - Rs.3,500\n" + MessageTranslations.TextsFor(Lang.English)["order-flow.undo.hint"], result);
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void An_amount_before_a_full_stop_is_not_cut_at_its_own_dot(string language)
    {
        var text = MessageTemplates.Get("order-payments.005", 3, "Hina", "Rs.1,000", "Rs.1,000", "Rs.3,600", "Rs.2,600", "");
        Assert.True(MessageTranslations.TryTranslate(text, language, out var shown));
        Assert.Contains("Rs.2,600", shown);
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void The_line_under_a_saved_order_is_translated(string language)
    {
        var text = MessageTemplates.Get("order-flow.edit.hint", 6);
        Assert.True(MessageTranslations.TryTranslate(text, language, out var shown));
        AssertNoRomanUrdu(new[] { shown });
        Assert.Contains("edit order 6", shown);
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void The_order_card_lines_the_order_detail_and_the_day_summary_word_are_translated(string language)
    {
        var texts = MessageTranslations.TextsFor(language);
        var card = string.Join("\n",
            MessageTemplates.Get("order-card.total", "Rs.1,500", "Rs.500", "Rs.1,000"),
            MessageTemplates.Get("order-card.payment", MessageTemplates.Get("order-flow.040")),
            MessageTemplates.Get("order-card.delivery", "Rs.200"),
            MessageTemplates.Get("order-notes.assumed"),
            "• " + MessageTemplates.Get("order-notes.payment"));
        Assert.True(MessageTranslations.TryTranslate(card, language, out var shown));
        Assert.DoesNotContain(new[] { "Baqi", "par cash", "farz", "Farz", "badalne" }, w => shown.Contains(w));
        Assert.Contains("Rs.1,000", shown);
        Assert.Contains("• " + texts["order-notes.payment"], shown);

        Assert.True(MessageTranslations.TryTranslate(MessageTemplates.Get("order-detail.listed", 4, "PENDING", 1), language, out var listed));
        Assert.DoesNotContain("list ka", listed);
        Assert.True(MessageTranslations.TryTranslate(MessageTemplates.Get("order-detail.cod", "UNPAID"), language, out var cod));
        Assert.DoesNotContain("par cash", cod);
        Assert.True(MessageTranslations.TryTranslate(MessageTemplates.Get("customer-card.last.days", 3, "PENDING"), language, out var last));
        Assert.DoesNotContain("din pehle", last);
        Assert.True(MessageTranslations.TryTranslate(MessageTemplates.Get("day-close.sale.today"), language, out var today));
        Assert.Equal(texts["day-close.sale.today"], today);
    }

    /// <summary>The custom-field files were copies of the Roman Urdu source, which every slot check accepts.</summary>
    [Theory]
    [MemberData(nameof(Languages))]
    public void Custom_field_messages_are_really_translated(string language)
    {
        var texts = MessageTranslations.TextsFor(language);
        var keys = MessageTemplates.All.Keys.Where(k => k.StartsWith("customfields.", StringComparison.Ordinal)).ToList();
        Assert.True(keys.Count >= 58);
        var roman = new System.Text.RegularExpressions.Regex(@"\b(nahi|likhein|chunein|hai|hain|karein|banayein|dekhein|hata|wapas|pehle|naam|jaise)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.All(keys, k => Assert.False(roman.IsMatch(texts[k]), $"{k}: {texts[k]}"));
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void Export_choices_and_the_help_button_are_translated_and_fit(string language)
    {
        foreach (var key in MessageTemplates.All.Keys.Where(k => k.StartsWith("export.list.", StringComparison.Ordinal)).Append("help.list.button"))
        {
            Assert.True(MessageTranslations.TryTranslate(MessageTemplates.Get(key), language, out var shown), key);
            Assert.Equal(MessageTranslations.TextsFor(language)[key], shown);
            Assert.True(shown.Length <= (key == "help.list.button" ? 20 : 24), $"{key}: {shown}");
        }
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OrderTrackerBot.Api.Controllers;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Infrastructure.WhatsApp;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>
/// Double taps and conflicting taps, end to end: a Cloud API webhook payload goes through the controller, the inbox, the queue, the
/// per-sender gate and the engine, and the bot's replies go out through the real <see cref="WhatsAppSender"/> (to a fake Graph API).
/// So the button ids and list row ids tapped here are exactly the ones WhatsApp would have been sent.
/// </summary>
public class TapIdempotencyTests : IDisposable
{
    private const string Phone = "923001234567";
    private const string Draft = "new order: Sara Khan, Shirt 2, 03001112222, Model Town Lahore";

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly ServiceProvider _services;
    private readonly WebhookWorkQueue _queue = new();
    private readonly WebhookInbox _inbox;
    private readonly FakeGraph _graph = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<ITurnInterpreter> _turn = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly Dictionary<string, TurnAction> _model = new();
    private FeatureOptions _features = new() { ShortcutButtons = false, ConfirmButtons = true, SuggestionButtons = false, SetupNudges = false, IndustryQuestion = false };
    private int _next;

    public TapIdempotencyTests()
    {
        var services = new ServiceCollection();
        services.AddScoped<IAppDbContext>(_ => _dbFactory.CreateContext());
        _services = services.BuildServiceProvider();
        _inbox = new WebhookInbox(_services.GetRequiredService<IServiceScopeFactory>(), _queue);

        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), Draft, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new AiMessageAnalysis
            {
                Intent = "new_order",
                IsOrderAttempt = true,
                Order = new AiOrderDraft
                {
                    CustomerName = "Sara Khan",
                    Phone = "03001112222",
                    Address = "Model Town Lahore",
                    Items = { new AiOrderItemDraft { ProductName = "Shirt", Quantity = 2 } }
                }
            });
        _turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TurnContext _, string text, AiImageInput? _, CancellationToken _) => _model.GetValueOrDefault(text));
    }

    public void Dispose()
    {
        _services.Dispose();
        _dbFactory.Dispose();
    }

    // ---- harness ----

    private sealed class FakeGraph : HttpMessageHandler
    {
        public List<JsonElement> Sent { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"messages\":[{{\"id\":\"wamid.out{Sent.Count}\"}}]}}", Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>One tappable option the bot sent: the message it belongs to and the id / title WhatsApp echoes back.</summary>
    private sealed record Tappable(string MessageId, string Id, string Title, bool IsRow);

    private List<Tappable> Tappables()
    {
        var found = new List<Tappable>();
        for (var i = 0; i < _graph.Sent.Count; i++)
        {
            if (!_graph.Sent[i].TryGetProperty("interactive", out var interactive)) continue;
            var action = interactive.GetProperty("action");
            if (action.TryGetProperty("buttons", out var buttons))
                foreach (var b in buttons.EnumerateArray())
                    found.Add(new Tappable($"wamid.out{i + 1}", b.GetProperty("reply").GetProperty("id").GetString()!, b.GetProperty("reply").GetProperty("title").GetString()!, false));
            if (action.TryGetProperty("sections", out var sections))
                foreach (var s in sections.EnumerateArray())
                foreach (var r in s.GetProperty("rows").EnumerateArray())
                    found.Add(new Tappable($"wamid.out{i + 1}", r.GetProperty("id").GetString()!, r.GetProperty("title").GetString()!, true));
        }
        return found;
    }

    private Tappable Button(string titlePart) => Tappables().Last(t => t.Title.Contains(titlePart, StringComparison.OrdinalIgnoreCase));

    /// <summary>The words of everything sent after the first <paramref name="skip"/> messages.</summary>
    private string SaidSince(int skip) => string.Join("\n---\n", _graph.Sent.Skip(skip).Select(m =>
        m.TryGetProperty("text", out var t) ? t.GetProperty("body").GetString()
        : m.GetProperty("interactive").GetProperty("body").GetProperty("text").GetString()));

    private object TextMessage(string text) => new { id = $"wamid.in{++_next}", from = Phone, type = "text", text = new { body = text } };

    private object TapMessage(Tappable tap) => tap.IsRow
        ? new { id = $"wamid.in{++_next}", from = Phone, type = "interactive", context = new { id = tap.MessageId }, interactive = new { type = "list_reply", list_reply = new { id = tap.Id, title = tap.Title } } }
        : new { id = $"wamid.in{++_next}", from = Phone, type = "interactive", context = new { id = tap.MessageId }, interactive = new { type = "button_reply", button_reply = new { id = tap.Id, title = tap.Title } } };

    private WhatsAppSender Sender() => new(new HttpClient(_graph),
        Options.Create(new WhatsAppOptions { AccessToken = "test", PhoneNumberId = "1", GraphApiBaseUrl = "https://graph.test" }),
        Mock.Of<IOptionsMonitor<WhatsAppTemplatesOptions>>(), NullLogger<WhatsAppSender>.Instance, Mock.Of<IIssueReporter>(), Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Production"));

    /// <summary>POSTs the messages to the webhook in one payload. They are queued, not handled.</summary>
    private async Task PostAsync(params object[] messages)
    {
        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(e => e.EnvironmentName).Returns("Development");
        var controller = new WhatsAppWebhookController(Options.Create(new WhatsAppOptions()), NullLogger<WhatsAppWebhookController>.Instance, _inbox, environment.Object, Mock.Of<OrderTrackerBot.Application.Abstractions.IIssueReporter>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var body = JsonSerializer.SerializeToUtf8Bytes(new { entry = new[] { new { changes = new[] { new { value = new { messages } } } } } });
        controller.HttpContext.Request.Body = new MemoryStream(body);
        Assert.IsType<OkResult>(await controller.Receive(CancellationToken.None));
    }

    /// <summary>Handles everything queued, as the worker does: one at a time, inside the per-sender gate, a fresh engine each.</summary>
    private async Task WorkAsync()
    {
        var reader = _queue.Reader(WebhookWorkQueue.LaneFor(Phone));
        var gate = new WebhookMessageGate(_services.GetRequiredService<IServiceScopeFactory>());
        while (reader.TryRead(out var work))
        {
            using var db = _dbFactory.CreateContext();
            var engine = new ConversationEngine(db, _ai.Object, Sender(), Mock.Of<IFounderAlertNotifier>(), features: _features, turn: _turn.Object, media: _media.Object);
            await gate.RunOnceAsync(work.From, work.MessageId, () => work.Handle(engine, default), default);
            await _inbox.CompleteAsync(work.MessageId!);
        }
    }

    private async Task SayAsync(string text)
    {
        await PostAsync(TextMessage(text));
        await WorkAsync();
    }

    /// <summary>Every tap is accepted by the webhook before the first one is handled: what a fast double tap looks like.</summary>
    private async Task TapFastAsync(params Tappable[] taps)
    {
        foreach (var tap in taps) await PostAsync(TapMessage(tap));
        await WorkAsync();
    }

    private async Task<int> SeedAsync(bool onboarded = true, ConversationState state = ConversationState.Idle)
    {
        using var db = _dbFactory.CreateContext();
        var seller = new Seller
        {
            WhatsAppPhoneNumber = Phone, BusinessName = onboarded ? "Ayesha Collections" : null!, OnboardingComplete = onboarded,
            Session = new ConversationSession { State = state }
        };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        db.Products.Add(new Product { SellerId = seller.Id, Name = "Shirt", Price = 1800, StockQty = 10 });
        await db.SaveChangesAsync();
        return seller.Id;
    }

    private async Task<T> QueryAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        using var db = _dbFactory.CreateContext();
        return await query(db);
    }

    private Task<int> OrdersAsync() => QueryAsync(db => db.Orders.CountAsync());

    // ---- the tests ----

    /// <summary>A register page is sent with register reading off (the live setup): refused with the three photo buttons.</summary>
    private async Task RejectRegisterPhotoAsync()
    {
        await SeedAsync();
        _features = new FeatureOptions { ModelFirst = "on", AiFirst = "on", LedgerOcr = false, DynamicAnswers = true, ShortcutButtons = false, ConfirmButtons = true, SuggestionButtons = false, SetupNudges = false, IndustryQuestion = false };
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.Is<AiImageInput?>(i => i != null), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TurnAction { Action = TurnAction.RegisterPage, LedgerRows = 12 });
        await PostAsync(new { id = $"wamid.in{++_next}", from = Phone, type = "image", image = new { id = "page-1" } });
        await WorkAsync();
        Assert.Contains("Roznamcha", SaidSince(0));
        _turn.Invocations.Clear();
        _ai.Invocations.Clear();
    }

    private void AssertNoModelRead()
    {
        Assert.Empty(_turn.Invocations);
        Assert.Empty(_ai.Invocations);
    }

    [Theory]
    [InlineData("Naya product", "Product add karne ke tareeqe", "product")]
    [InlineData("Order mein", "Naya customer", "order-pick-customer")]
    [InlineData("Kharcha", "Kiraya", "expense")]
    public async Task A_photo_button_after_a_refused_register_page_opens_its_job_at_once(string button, string expected, string job)
    {
        await RejectRegisterPhotoAsync();
        var sent = _graph.Sent.Count;

        await TapFastAsync(Button(button));

        AssertNoModelRead();
        Assert.Contains(expected, SaidSince(sent) + string.Join("\n", Tappables().Select(t => t.Title)));
        Assert.DoesNotContain("samajh raha hoon", SaidSince(sent));
        var ctx = SessionContextData.FromJson((await QueryAsync(db => db.Sessions.SingleAsync())).ContextJson);
        Assert.Equal(job, ctx.TapJob);
        Assert.Null(ctx.PendingPictureMediaIds);
    }

    [Theory]
    [InlineData("Naya product", "product")]
    [InlineData("Order mein", "order-pick-customer")]
    [InlineData("Kharcha", "expense")]
    public async Task The_same_words_typed_open_the_job_without_a_model(string text, string job)
    {
        await RejectRegisterPhotoAsync();

        await SayAsync(text);

        AssertNoModelRead();
        Assert.Equal(job, SessionContextData.FromJson((await QueryAsync(db => db.Sessions.SingleAsync())).ContextJson).TapJob);
    }

    [Fact]
    public async Task A_photo_button_leaves_an_open_which_one_question()
    {
        await RejectRegisterPhotoAsync();
        var button = Button("Naya product");
        using (var db = _dbFactory.CreateContext())
        {
            var session = await db.Sessions.SingleAsync();
            var ctx = SessionContextData.FromJson(session.ContextJson);
            ctx.ClarificationOptions = new List<string> { "Order dena", "Kuch aur" };
            session.ContextJson = ctx.ToJson();
            session.State = ConversationState.AwaitingClarificationChoice;
            await db.SaveChangesAsync();
        }

        await TapFastAsync(button);

        AssertNoModelRead();
        var after = await QueryAsync(db => db.Sessions.SingleAsync());
        Assert.Equal(ConversationState.Idle, after.State);
        Assert.Equal("product", SessionContextData.FromJson(after.ContextJson).TapJob);
    }

    // A plain (unscoped) id, as on the shortcut bar and scheduled messages: still a tap, so an unknown one gets the "old button" line.
    [Theory]
    [InlineData("btn_1", "Koi purana button")]
    [InlineData("lbl:Koi purana sa button", "Koi purana…")]
    public async Task An_unknown_button_is_never_sent_to_a_model(string id, string title)
    {
        await RejectRegisterPhotoAsync();
        var sent = _graph.Sent.Count;

        await TapFastAsync(new Tappable("wamid.old", id, title, false));

        AssertNoModelRead();
        Assert.Contains("purane sawal ka tha", SaidSince(sent));
    }

    [Fact]
    public async Task Yes_then_Yes_on_a_delivered_confirmation_does_not_answer_the_COD_question()
    {
        var sellerId = await SeedAsync();
        var orderId = await QueryAsync(async db =>
        {
            var customer = new Customer { SellerId = sellerId, Name = "Sara Khan" };
            var order = new Order { SellerId = sellerId, Customer = customer, Status = OrderStatus.Shipped, PaymentMethod = OrderPaymentMethod.Cod, Subtotal = 1800, Total = 1800 };
            db.Orders.Add(order);
            await db.SaveChangesAsync();
            return order.Id;
        });
        _features = new FeatureOptions { ModelFirst = "on", ShortcutButtons = false, ConfirmButtons = true, SuggestionButtons = false, SetupNudges = false, IndustryQuestion = false };
        var text = $"Sara wala order #{orderId} ka status badal dena";
        _model[text] = new TurnAction { Action = TurnAction.UpdateStatus, Status = "delivered", OrderId = orderId };
        await SayAsync(text);
        var yes = Button("Yes");

        await TapFastAsync(yes, yes);

        var saved = await QueryAsync(db => db.Orders.SingleAsync());
        Assert.Equal(OrderStatus.Delivered, saved.Status);
        Assert.Equal(PaymentStatus.Unpaid, saved.PaymentStatus);
        Assert.Equal(ConversationState.AwaitingCodCollectedConfirmation, await QueryAsync(async db => (await db.Sellers.Include(s => s.Session).SingleAsync()).Session!.State));
    }

    [Fact]
    public async Task Haan_then_Nahi_on_the_shop_name_saves_the_name_and_no_city()
    {
        await SeedAsync(onboarded: false, state: ConversationState.OnboardingStartChoice);
        _ai.Setup(a => a.LooksLikeBusinessNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await SayAsync("Ali Clothing");

        await TapFastAsync(Button("Haan"), Button("Nahi"));

        var seller = await QueryAsync(db => db.Sellers.Include(s => s.Session).SingleAsync());
        Assert.Equal("Ali Clothing", seller.BusinessName);
        Assert.Null(seller.City);
        Assert.Equal(ConversationState.OnboardingOptionalDetails, seller.Session!.State);
    }

    [Fact]
    public async Task Save_then_Cancel_on_a_draft_keeps_one_order_and_says_the_step_is_done()
    {
        await SeedAsync();
        await SayAsync(Draft);
        var save = Button("Save");
        var cancel = Button("Cancel");

        await TapFastAsync(save);
        var before = _graph.Sent.Count;
        await TapFastAsync(cancel);

        Assert.Equal(1, await OrdersAsync());
        Assert.Equal(OrderStatus.Pending, await QueryAsync(db => db.Orders.Select(o => o.Status).SingleAsync()));
        Assert.Equal(MessageTemplates.Get("order-notes.already"), SaidSince(before));
    }

    [Fact]
    public async Task Save_then_Save_saves_once_deducts_stock_once_and_the_second_tap_is_silent()
    {
        await SeedAsync();
        await SayAsync(Draft);
        var save = Button("Save");

        await TapFastAsync(save);
        var before = _graph.Sent.Count;
        await TapFastAsync(save);

        Assert.Equal(1, await OrdersAsync());
        Assert.Equal(8, await QueryAsync(db => db.Products.Select(p => p.StockQty).SingleAsync()));
        Assert.Equal(before, _graph.Sent.Count);
    }

    [Fact]
    public async Task Save_then_Cancel_on_a_product_preview_keeps_one_product()
    {
        await SeedAsync();
        _features = new FeatureOptions { ProductConfirmation = true, ShortcutButtons = false, ConfirmButtons = true, SuggestionButtons = false, SetupNudges = false, IndustryQuestion = false };
        await SayAsync("Frock - 1800");
        var save = Button("Save");
        var cancel = Button("Cancel");

        await TapFastAsync(save, cancel);

        Assert.Equal(1, await QueryAsync(db => db.Products.CountAsync(p => p.Name == "Frock" && p.IsActive)));
        Assert.Contains(MessageTemplates.Get("order-notes.already"), SaidSince(0));
    }

    [Fact]
    public async Task Both_taps_in_one_webhook_payload_behave_the_same()
    {
        await SeedAsync();
        await SayAsync(Draft);

        await PostAsync(TapMessage(Button("Save")), TapMessage(Button("Cancel")));
        await WorkAsync();

        Assert.Equal(1, await OrdersAsync());
        Assert.Contains(MessageTemplates.Get("order-notes.already"), SaidSince(0));
    }

    [Fact]
    public async Task Both_taps_in_two_concurrent_posts_save_one_order()
    {
        await SeedAsync();
        await SayAsync(Draft);
        var save = TapMessage(Button("Save"));
        var again = TapMessage(Button("Save"));

        await Task.WhenAll(PostAsync(save), PostAsync(again));
        await WorkAsync();

        Assert.Equal(1, await OrdersAsync());
    }

    [Fact]
    public async Task An_old_Yes_does_not_answer_a_later_question_asked_as_plain_text()
    {
        await SeedAsync();
        await SayAsync("reset account");
        var oldYes = Button("Yes");
        await SayAsync("no");
        _features = new FeatureOptions { ShortcutButtons = false, ConfirmButtons = false, SuggestionButtons = false, SetupNudges = false, IndustryQuestion = false };
        await SayAsync(Draft);

        await TapFastAsync(oldYes);

        Assert.Equal(0, await OrdersAsync());
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, await QueryAsync(async db => (await db.Sellers.Include(s => s.Session).SingleAsync()).Session!.State));
    }

    [Fact]
    public async Task An_old_Yes_does_not_apply_a_loyalty_discount_asked_as_plain_text()
    {
        var sellerId = await SeedAsync();
        await QueryAsync(async db =>
        {
            db.LoyaltyRules.Add(new LoyaltyRule { SellerId = sellerId, OrderThreshold = 1, DiscountPercent = 10 });
            return await db.SaveChangesAsync();
        });
        _features = new FeatureOptions { Loyalty = true, ShortcutButtons = false, ConfirmButtons = true, SuggestionButtons = false, SetupNudges = false, IndustryQuestion = false };
        await SayAsync("reset account");
        var oldYes = Button("Yes");
        await SayAsync("no");
        _features.ConfirmButtons = false;
        await SayAsync(Draft);
        await SayAsync("yes");
        Assert.Equal(ConversationState.AwaitingLoyaltyDiscountConfirmation, await QueryAsync(async db => (await db.Sellers.Include(s => s.Session).SingleAsync()).Session!.State));

        await TapFastAsync(oldYes);

        Assert.Equal(0, await QueryAsync(db => db.Orders.Select(o => o.DiscountAmount).SingleAsync()));
    }

    [Fact]
    public async Task An_old_Yes_is_still_rejected_after_a_restart()
    {
        await SeedAsync();
        await SayAsync("reset account");
        var oldYes = Button("Yes");
        await SayAsync("no");
        await SayAsync(Draft);

        // Nothing in memory survives: every message here already gets a new engine, sender, controller and gate. Only the database is shared.
        var before = _graph.Sent.Count;
        await TapFastAsync(oldYes);

        Assert.Equal(0, await OrdersAsync());
        Assert.Equal(MessageTemplates.Get("order-notes.stale"), SaidSince(before));
    }

    [Fact]
    public async Task A_menu_row_works_twice()
    {
        await SeedAsync();
        await SayAsync("menu");
        var orders = Tappables().Last(t => t.IsRow && t.Id.EndsWith("menu orders", StringComparison.Ordinal));

        var before = _graph.Sent.Count;
        await TapFastAsync(orders, orders);

        Assert.Equal(2, _graph.Sent.Count - before);
    }

    [Fact]
    public async Task An_older_navigation_tap_works_and_the_open_draft_is_asked_again_with_live_buttons()
    {
        await SeedAsync();
        await SayAsync("menu");
        var orders = Tappables().Last(t => t.IsRow && t.Id.EndsWith("menu orders", StringComparison.Ordinal));
        await SayAsync(Draft);
        var firstSave = Button("Save");

        var before = _graph.Sent.Count;
        await TapFastAsync(orders);
        Assert.DoesNotContain(MessageTemplates.Get("order-notes.stale"), SaidSince(before));

        var askedAgain = Button("Save");
        Assert.NotEqual(firstSave.Id, askedAgain.Id);
        before = _graph.Sent.Count;
        await TapFastAsync(firstSave);
        Assert.Equal(0, await OrdersAsync());
        Assert.Equal(MessageTemplates.Get("order-notes.stale"), SaidSince(before));

        await TapFastAsync(askedAgain);
        Assert.Equal(1, await OrdersAsync());
    }

    [Theory]
    [InlineData("📋 Menu")]
    [InlineData("📋 مینو")]
    [InlineData("📋 Rozana")]
    [InlineData("📋 روزانہ")]
    [InlineData("➕ Naya order")]
    [InlineData("➕ New order")]
    [InlineData("➕ نیا آرڈر")]
    [InlineData("📦 New Order")]
    [InlineData("catalog")]
    [InlineData("📋 Catalog dekhein")]
    [InlineData("menu reports")]
    [InlineData("today's summary")]
    [InlineData("help")]
    [InlineData("➡️ orders next")]
    [InlineData("⬅️ orders prev")]
    [InlineData("➡️ catalog next")]
    [InlineData("⬅️ catalog prev")]
    [InlineData("catalog a-z")]
    [InlineData("Receipt 12")]
    public async Task Navigation_is_checked_before_the_stale_rejection(string value)
    {
        await SeedAsync();

        await TapFastAsync(new Tappable("wamid.old", "p:deadbeef:" + value, value, IsRow: true));

        var said = SaidSince(0);
        Assert.DoesNotContain(MessageTemplates.Get("order-notes.stale"), said);
        Assert.DoesNotContain(MessageTemplates.Get("order-notes.already"), said);
    }

    [Theory]
    [InlineData("Yes")]
    [InlineData("✅ Save")]
    [InlineData("Haan")]
    [InlineData("2")]
    [InlineData("mark 1 paid")]
    public async Task An_answer_from_an_unknown_prompt_is_rejected(string value)
    {
        await SeedAsync();

        await TapFastAsync(new Tappable("wamid.old", "p:deadbeef:" + value, value, IsRow: true));

        Assert.Equal(MessageTemplates.Get("order-notes.stale"), SaidSince(0));
    }

    [Fact]
    public async Task Several_rows_of_the_newest_paid_picker_each_work_once()
    {
        var sellerId = await SeedAsync();
        await QueryAsync(async db =>
        {
            foreach (var name in new[] { "Sara Khan", "Bilal Ahmed" })
                db.Orders.Add(new Order { SellerId = sellerId, Customer = new Customer { SellerId = sellerId, Name = name }, Subtotal = 1800, Total = 1800, CreatedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });
        _features.SuggestionButtons = true;
        await SayAsync("unpaid orders");
        var rows = Tappables().Where(t => t.IsRow && t.Id.Contains(" paid")).ToList();
        Assert.Equal(2, rows.Count);

        await TapFastAsync(rows[0], rows[0], rows[1]);

        Assert.Equal(2, await QueryAsync(db => db.Orders.CountAsync(o => o.PaymentStatus == PaymentStatus.Paid)));
    }

    [Fact]
    public async Task Every_id_on_a_confirmation_is_scoped_to_one_short_prompt_id()
    {
        await SeedAsync();
        await SayAsync(Draft);

        var ids = Tappables().Select(t => t.Id).ToList();

        Assert.Equal(3, ids.Count);
        Assert.All(ids, id => Assert.Matches("^p:[0-9a-f]{8}:.+$", id));
        Assert.Single(ids.Select(id => id[..11]).Distinct());
    }
}

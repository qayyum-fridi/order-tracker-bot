using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;
using Xunit.Abstractions;

namespace OrderTrackerBot.Tests;

public class MvpAuditTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly ITestOutputHelper _out;
    private readonly List<string> _sent = new();
    public MvpAuditTests(ITestOutputHelper o) => _out = o;
    public void Dispose() => _dbFactory.Dispose();

    private bool? _isName;

    private (AppDbContext Db, ConversationEngine Engine) Setup(bool onboarded, ConversationState state = ConversationState.Idle, Action<Seller>? tweak = null)
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Shop", OnboardingComplete = onboarded, Session = new ConversationSession { State = state } };
        tweak?.Invoke(seller);
        db.Sellers.Add(seller);
        db.SaveChanges();
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, t, _) => _sent.Add(b + " [" + string.Join("|", t) + "]")).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, b, _, sec, _) => _sent.Add(b + " {" + string.Join("|", sec.SelectMany(x => x.Rows).Select(r => r.Title)) + "}")).Returns(Task.CompletedTask);
        var ai = new Mock<IAiOrderAssistant>();
        ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        ai.Setup(a => a.LooksLikeBusinessNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _isName);
        return (db, new ConversationEngine(db, ai.Object, sender.Object, Mock.Of<IFounderAlertNotifier>()));
    }

    private async Task Say(ConversationEngine e, string m) { _sent.Clear(); await e.HandleIncomingMessageAsync(Phone, m, default); foreach (var s in _sent) _out.WriteLine($"[{m}] -> {s.Replace("\n", " ⏎ ")}"); }

    [Theory]
    [InlineData("kya haal hai")]
    [InlineData("assalam o alaikum")]
    [InlineData("hello ji")]
    public async Task F2_AGreetingIsNotOfferedAsTheShopName(string greeting)
    {
        _isName = false;   // the AI reads any greeting or small talk as "not a name"
        var (db, e) = Setup(false, ConversationState.OnboardingStartChoice);
        await Say(e, greeting);
        Assert.DoesNotContain(_sent, m => m.Contains("dukaan ka naam"));
    }

    [Fact]
    public async Task F2_ARealShopNameIsStillOfferedForConfirmation()
    {
        _isName = true;
        var (db, e) = Setup(false, ConversationState.OnboardingStartChoice);
        await Say(e, "Ali Clothing House");
        Assert.Contains(_sent, m => m.Contains("dukaan ka naam"));
    }

    [Fact]
    public async Task F2_WithNoAiAnswer_TheNameIsStillOnlyAskedNeverSaved()
    {
        _isName = null;
        var (db, e) = Setup(false, ConversationState.OnboardingStartChoice);
        await Say(e, "kya haal hai");
        Assert.Contains(_sent, m => m.Contains("dukaan ka naam"));          // the yes / no confirmation protects the name
        Assert.Equal("Shop", db.Sellers.AsNoTracking().Single().BusinessName);
    }

    [Fact]
    public async Task F16_MenuBeforeAShopTypeSaysNotSelectedYet()
    {
        var (db, e) = Setup(false, ConversationState.OnboardingIndustry);
        await Say(e, "menu");
        Assert.Contains(_sent, m => m.Contains("abhi select nahi"));
        Assert.DoesNotContain(_sent, m => m.Contains("General dukaan"));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("nahi")]
    [InlineData("band karo")]
    public async Task F6_CancelOnTheNewOrderCustomerListLeavesTheFlow(string word)
    {
        var (db, e) = Setup(true, tweak: s => s.Session!.ContextJson = new SessionContextData { TapJob = "order-pick-customer" }.ToJson());
        await Say(e, word);
        Assert.Contains(_sent, m => m.Contains("Naya order chhod diya"));
        Assert.Null(SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson).TapJob);
    }

    [Fact]
    public async Task F12_AnEmptyOrderLookupSaysWhatToTypeNext_WithAMenuButton()
    {
        var (db, e) = Setup(true);
        await Say(e, "Zara ka order");
        Assert.Contains(_sent, m => m.Contains("orders today") && m.Contains("[📋 Menu]"));
    }

    [Fact]
    public async Task F11_MovingADeliveredPaidOrderBackAsksFirst()
    {
        var (db, e) = Setup(true);
        var seller = db.Sellers.Single();
        var customer = new Customer { SellerId = seller.Id, Name = "Sara" };
        db.Customers.Add(customer);
        db.SaveChanges();
        var order = new Order { SellerId = seller.Id, CustomerId = customer.Id, Status = OrderStatus.Delivered, PaymentStatus = PaymentStatus.Paid, Subtotal = 1800, Total = 1800, CreatedAt = DateTime.UtcNow };
        db.Orders.Add(order);
        db.SaveChanges();

        await Say(e, $"mark #{order.Id} shipped");
        Assert.Equal(OrderStatus.Delivered, db.Orders.AsNoTracking().Single().Status);
        Assert.Contains(_sent, m => m.Contains(ConversationEngine.RegressYesTap) && m.Contains(ConversationEngine.RegressNoTap));

        await Say(e, ConversationEngine.RegressNoTap);
        Assert.Equal(OrderStatus.Delivered, db.Orders.AsNoTracking().Single().Status);

        await Say(e, $"mark #{order.Id} shipped");
        await Say(e, ConversationEngine.RegressYesTap);
        Assert.Equal(OrderStatus.Shipped, db.Orders.AsNoTracking().Single().Status);
    }

    private static string Draft(string? phone, string field, decimal price = 1800, int qty = 1, string product = "Shirt") => new SessionContextData
    {
        PendingMissingField = field, PendingOrderAskedAt = DateTime.UtcNow,
        PendingOrder = new PendingOrderData { CustomerName = "Sara", Phone = phone,
            Items = { new PendingOrderItemData { ProductName = product, Quantity = qty, UnitPrice = price } } },
    }.ToJson();

    [Fact]
    public async Task F3_ADeliveryShopIsAskedForTheAddress_ThenCanSkipIt()
    {
        var (db, e) = Setup(true, ConversationState.AwaitingOrderMissingFields,
            s => { s.SalesMode = "delivery"; s.Session!.ContextJson = Draft(null, "Phone"); });
        await Say(e, "03001234567");
        Assert.Contains(_sent, m => m.Contains("delivery address"));
        Assert.Equal("Address", SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson).PendingMissingField);
        await Say(e, "skip");
        var ctx = SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson);
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, db.Sessions.AsNoTracking().Single().State);
        Assert.Null(ctx.PendingOrder!.Address);
    }

    [Fact]
    public async Task F3_ACounterShopIsNotAskedForTheAddress()
    {
        var (db, e) = Setup(true, ConversationState.AwaitingOrderMissingFields, s => { s.SalesMode = "counter"; s.Session!.ContextJson = Draft(null, "Phone"); });
        await Say(e, "03001234567");
        Assert.DoesNotContain(_sent, m => m.Contains("delivery address"));
    }

    [Fact]
    public async Task F7_AnOrderWorthNothingIsNeverSaved()
    {
        var (db, e) = Setup(true, ConversationState.AwaitingOrderConfirmation, s => s.Session!.ContextJson = Draft("03001234567", "", price: 0));
        await Say(e, "yes");
        Assert.Empty(db.Orders);
        Assert.Contains(_sent, m => m.Contains("Rs.0"));
    }

    [Fact]
    public async Task F8_ShortStockKeepsTheDraft_AndSaveAnywaySavesIt()
    {
        var (db, e) = Setup(true, ConversationState.AwaitingOrderConfirmation, s =>
        {
            s.Products.Add(new Product { Name = "Shirt", Price = 1800, StockQty = 1 });
            s.Session!.ContextJson = Draft("03001234567", "", qty: 3);
        });
        await Say(e, "yes");
        Assert.Empty(db.Orders);
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, db.Sessions.AsNoTracking().Single().State);
        Assert.NotNull(SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson).PendingOrder);
        Assert.Contains(_sent, m => m.Contains("stock kam", StringComparison.OrdinalIgnoreCase) && m.Contains(ConversationEngine.ShortStockSaveTap));
        await Say(e, ConversationEngine.ShortStockSaveTap);
        Assert.Single(db.Orders);
    }

    [Fact]
    public async Task F10_AQueuedRequestWaitsForAnUnsavedDraft()
    {
        var queued = new QueuedModelTurn(new TurnAction { Action = TurnAction.ShowCatalog }, "catalog dikhao");
        var (db, e) = Setup(true, ConversationState.Idle, s => s.Session!.ContextJson = new SessionContextData
        {
            PendingOrder = new PendingOrderData { CustomerName = "Sara", Items = { new PendingOrderItemData { ProductName = "Shirt", Quantity = 1, UnitPrice = 1800 } } },
            ModelQueue = { queued },
        }.ToJson());
        await Say(e, "ok");
        var ctx = SessionContextData.FromJson(db.Sessions.AsNoTracking().Single().ContextJson);
        Assert.Single(ctx.ModelQueue);          // not replayed over the draft
        Assert.NotNull(ctx.PendingOrder);
    }

    [Theory]
    [InlineData("english")]
    [InlineData("urdu_script")]
    public void ShopTypeRowTitles_FitTheListRowLimit_InEveryLanguage(string language)
    {
        foreach (var p in IndustryProfiles.All.Append(IndustryProfiles.General))
        {
            Assert.True(MessageTranslations.TryTranslate(p.Title, language, out var shown), $"{p.Title} has no {language} text");
            Assert.True(shown.Length <= 24, $"{language}: '{shown}' is {shown.Length} chars");
        }
    }

    private static readonly ConversationState[] OwnDraftOrSetup =
    {
        ConversationState.Idle, ConversationState.AwaitingOrderConfirmation, ConversationState.AwaitingOrderMissingFields, ConversationState.AwaitingMultiOrderConfirmation,
        ConversationState.AwaitingOrderGroupingChoice, ConversationState.OnboardingBusinessName, ConversationState.OnboardingCatalogSize, ConversationState.OnboardingAddProduct,
        ConversationState.OnboardingLanguage, ConversationState.OnboardingOptionalDetails, ConversationState.OnboardingStartChoice, ConversationState.OnboardingIndustry,
    };

    public static IEnumerable<object[]> EscapeCases() =>
        from st in Enum.GetValues<ConversationState>().Except(OwnDraftOrSetup)
        from word in new[] { "cancel", "band karo", "menu", "help", "guide" }
        select new object[] { st, word };

    [Theory]
    [MemberData(nameof(EscapeCases))]
    public async Task EveryQuestionState_CanBeLeft_WithCancelMenuHelpGuide(ConversationState state, string word)
    {
        // The support-reply editor takes the text exactly as written (it is the message to a buyer), so menu / help / guide there are the reply itself.
        if (state == ConversationState.AwaitingSupportReplyEdit && word is "menu" or "help" or "guide") return;
        var (db, e) = Setup(true, state);
        await Say(e, word);
        var after = db.Sessions.AsNoTracking().Single().State;
        Assert.NotEmpty(_sent);
        // "guide" opens the guide (its own flow); "menu" / "help" on the duplicate question answer and keep that one question open.
        var ok = after == ConversationState.Idle || word == "guide" && after == ConversationState.AwaitingGuideStep
            || state == ConversationState.AwaitingDuplicateOrderConfirmation && word is "menu" or "help" or "guide";
        Assert.True(ok, $"{state} + '{word}' left the state at {after}");
    }

    [Fact]
    public async Task ASecondRefusedAnswerGetsTheThreePartGuidance_AndTheExitButtonWorks()
    {
        var (db, e) = Setup(true, ConversationState.AwaitingReceiptOrderChoice);
        await Say(e, "asdf qwer");
        Assert.DoesNotContain(_sent, m => m.Contains("Yeh sawal abhi khula hai"));      // the first refusal keeps the step's own message
        await Say(e, "asdf qwer");
        Assert.Contains(_sent, m => m.Contains("Yeh sawal abhi khula hai") && m.Contains("cancel") && m.Contains("[" + ConversationEngine.LoopExitTap + "|" + ConversationEngine.LoopMenuTap + "]"));
        await Say(e, ConversationEngine.LoopExitTap);
        Assert.Equal(ConversationState.Idle, db.Sessions.AsNoTracking().Single().State);
    }

    [Fact]
    public async Task TheMenuButtonUnderTheGuidanceOpensTheMenu()
    {
        var (db, e) = Setup(true, ConversationState.AwaitingReceiptOrderChoice);
        await Say(e, ConversationEngine.LoopMenuTap);
        Assert.Equal(ConversationState.Idle, db.Sessions.AsNoTracking().Single().State);
        Assert.Contains(_sent, m => m.Contains("Main Menu"));
    }
}

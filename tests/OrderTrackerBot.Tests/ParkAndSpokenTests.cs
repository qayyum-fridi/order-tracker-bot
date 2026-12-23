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

namespace OrderTrackerBot.Tests;

// Parking (a new voice request while a YES / tap is open is kept and runs once that is answered) and spoken summaries (a list or a long
// reply to a voice note gets a short voice version). The model's answers are scripted, so no key is needed.
public class ParkAndSpokenTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private readonly List<string> _spoken = new();
    private readonly Dictionary<string, TurnAction> _model = new();
    private readonly List<TurnContext> _contexts = new();
    private string _transcript = "";
    private int _notes, _saraId, _bilalId;
    private bool _confirmProducts;

    public void Dispose() => _dbFactory.Dispose();

    private async Task<(AppDbContext Db, Func<string, Task> Type, Func<string, Task> Speak)> ShopAsync()
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", BusinessType = "Clothing", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        var shirt = new Product { SellerId = seller.Id, Name = "Shirt", Price = 1800 };
        db.Products.Add(shirt);
        var sara = new Customer { SellerId = seller.Id, Name = "Sara Khan", Phone = "03004445566" };
        var bilal = new Customer { SellerId = seller.Id, Name = "Bilal Ahmed", Phone = "03215557788" };
        db.Customers.AddRange(sara, bilal);
        await db.SaveChangesAsync();
        (_saraId, _bilalId) = (sara.Id, bilal.Id);
        foreach (var (customer, hoursAgo) in new[] { (sara, 5), (bilal, 2) })
        {
            var order = new Order { SellerId = seller.Id, CustomerId = customer.Id, CreatedAt = DateTime.UtcNow.AddHours(-hoursAgo), Subtotal = 1800, Total = 1800 };
            order.Items.Add(new OrderItem { ProductId = shirt.Id, ProductNameSnapshot = "Shirt", UnitPrice = 1800, Quantity = 1 });
            db.Orders.Add(order);
        }
        await db.SaveChangesAsync();

        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendVoiceNoteAsync(Phone, It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var older = new Mock<IAiOrderAssistant>();
        older.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TurnContext c, string text, AiImageInput? _, CancellationToken _) => { _contexts.Add(c); return _model.GetValueOrDefault(text); });
        var media = new Mock<IWhatsAppMediaClient>();
        media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ((byte[] Bytes, string MimeType)?)(System.Text.Encoding.UTF8.GetBytes($"note-{++_notes}" + new string('.', 4096)), "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.Setup(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _transcript);
        var speech = new Mock<ISpeechSynthesizer>();
        speech.Setup(s => s.IsConfigured).Returns(true);
        speech.Setup(s => s.SynthesizeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((t, _) => _spoken.Add(t)).ReturnsAsync(new byte[] { 1, 2, 3 });
        var features = new FeatureOptions { ModelFirst = "on", MvpOnly = true, SpokenReplies = true, ShortcutButtons = false, SuggestionButtons = false, ProductConfirmation = _confirmProducts };

        ConversationEngine Engine() => new(db, older.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), media: media.Object, features: features,
            transcriber: transcriber.Object, turn: turn.Object, speech: speech.Object);
        return (db,
            async text => await Engine().HandleIncomingMessageAsync(Phone, text, default),
            async transcript => { _transcript = transcript; await Engine().HandleAudioMessageAsync(Phone, $"media-{_notes}", $"wamid-{_notes}-{transcript.Length}"); });
    }

    private static async Task<int> OrderOf(AppDbContext db, int customerId) => (await db.Orders.AsNoTracking().SingleAsync(o => o.CustomerId == customerId)).Id;

    // ----- Parking -----

    [Fact]
    public async Task ANewVoiceRequest_WhileAYesIsOpen_IsKept_TheOpenQuestionIsAnsweredFirst_ThenItRuns()
    {
        var (db, type, speak) = await ShopAsync();
        using var _ = db;
        var saraOrder = await OrderOf(db, _saraId);
        // The bot is waiting for YES to mark Sara's order shipped.
        var session = await db.Sessions.SingleAsync();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.ModelStatusOrderId = saraOrder;
        ctx.ModelStatusValue = "shipped";
        session.ContextJson = ctx.ToJson();
        session.State = ConversationState.AwaitingModelStatusConfirmation;
        await db.SaveChangesAsync();
        const string note = "acha suno Bilal ka number ab 03001112222 kar do";
        _model[note] = new TurnAction { Action = TurnAction.EditCustomer, CustomerName = "Bilal", Field = "phone", Value = "03001112222" };

        await speak(note);
        Assert.Contains(_sent, m => m.StartsWith(MessageTemplates.Get("park.001", "").Split('\n')[0]));
        Assert.Equal(ConversationState.AwaitingModelStatusConfirmation, (await db.Sessions.AsNoTracking().SingleAsync()).State);   // the open question stays
        Assert.Equal("03215557788", (await db.Customers.AsNoTracking().SingleAsync(c => c.Id == _bilalId)).Phone);

        await type("yes");   // the open question: Sara's order shipped
        Assert.Equal(OrderStatus.Shipped, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == saraOrder)).Status);
        Assert.Contains(_sent, m => m.Contains("Bilal Ahmed") && m.Contains("03001112222"));   // the kept request now asks its YES

        await type("yes");
        Assert.Equal("03001112222", (await db.Customers.AsNoTracking().SingleAsync(c => c.Id == _bilalId)).Phone);
    }

    /// <summary>The bot waits for YES to mark Sara's order shipped.</summary>
    private async Task<int> WaitForShippedYesAsync(AppDbContext db)
    {
        var saraOrder = await OrderOf(db, _saraId);
        var session = await db.Sessions.SingleAsync();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.ModelStatusOrderId = saraOrder;
        ctx.ModelStatusValue = "shipped";
        session.ContextJson = ctx.ToJson();
        session.State = ConversationState.AwaitingModelStatusConfirmation;
        await db.SaveChangesAsync();
        return saraOrder;
    }

    [Fact]
    public async Task ATypedNewRequest_WhileAYesIsOpen_IsKept_NotReadAsNo_ThenRunsAfterTheAnswer()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var saraOrder = await WaitForShippedYesAsync(db);
        const string message = "acha suno Bilal ka number ab 03001112222 kar do";
        _model[message] = new TurnAction { Action = TurnAction.EditCustomer, CustomerName = "Bilal", Field = "phone", Value = "03001112222" };

        await type(message);
        Assert.Contains(_sent, m => m.StartsWith(MessageTemplates.Get("park.001", "").Split('\n')[0]));
        Assert.Equal(ConversationState.AwaitingModelStatusConfirmation, (await db.Sessions.AsNoTracking().SingleAsync()).State);
        Assert.Equal(OrderStatus.Pending, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == saraOrder)).Status);   // not taken as a NO either

        await type("yes");
        Assert.Equal(OrderStatus.Shipped, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == saraOrder)).Status);
        Assert.Contains(_sent, m => m.Contains("Bilal Ahmed") && m.Contains("03001112222"));

        await type("yes");
        Assert.Equal("03001112222", (await db.Customers.AsNoTracking().SingleAsync(c => c.Id == _bilalId)).Phone);
    }

    [Fact]
    public async Task AModelPriceEdit_IsBoundToTheProductAsked_AProductRemovedBeforeYesIsNotChanged()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string message = "Shirt ki qeemat 2000 kar do";
        _model[message] = new TurnAction { Action = TurnAction.EditProduct, Products = new List<AiNewProduct> { new() { Name = "Shirt", Price = 2000 } } };

        await type(message);
        var shirt = await db.Products.SingleAsync(p => p.Name == "Shirt");
        Assert.Equal(ConversationState.AwaitingModelStatusConfirmation, (await db.Sessions.AsNoTracking().SingleAsync()).State);
        shirt.IsActive = false;   // the catalog changes while the question is open
        await db.SaveChangesAsync();

        await type("yes");
        Assert.Equal(1800, (await db.Products.AsNoTracking().SingleAsync(p => p.Id == shirt.Id)).Price);
        Assert.Contains(_sent, m => m == MessageTemplates.Get("commands.026", "Shirt"));
    }

    [Fact]
    public async Task AModelPriceEdit_ForAnUnknownProduct_IsRefusedBeforeAskingYes()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string message = "Stole ki qeemat 500 kar do";
        _model[message] = new TurnAction { Action = TurnAction.EditProduct, Products = new List<AiNewProduct> { new() { Name = "Stole", Price = 500 } } };

        await type(message);

        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);
        Assert.Contains(_sent, m => m == MessageTemplates.Get("commands.026", "Stole"));
    }

    [Fact]
    public async Task AModelRestore_ThatFitsSeveralRemovedProducts_ListsThemAndRestoresNone()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var seller = await db.Sellers.SingleAsync();
        db.Products.AddRange(new Product { SellerId = seller.Id, Name = "Frock Red", Price = 900, IsActive = false },
            new Product { SellerId = seller.Id, Name = "Frock Blue", Price = 950, IsActive = false });
        await db.SaveChangesAsync();
        const string message = "Frock wapas lagao";
        _model[message] = new TurnAction { Action = TurnAction.RestoreProduct, Products = new List<AiNewProduct> { new() { Name = "Frock" } } };

        await type(message);

        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);   // no YES question for a guessed product
        Assert.Contains(_sent, m => m.Contains("Frock Red") && m.Contains("Frock Blue"));
        Assert.DoesNotContain(await db.Products.AsNoTracking().ToListAsync(), p => p.Name.StartsWith("Frock") && p.IsActive);
    }

    [Fact]
    public async Task AModelRestore_WithAnExactName_PicksThatProduct_EvenWhenOthersContainTheWord()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var seller = await db.Sellers.SingleAsync();
        var plain = new Product { SellerId = seller.Id, Name = "Frock", Price = 900, IsActive = false };
        db.Products.AddRange(plain, new Product { SellerId = seller.Id, Name = "Frock Blue", Price = 950, IsActive = false });
        await db.SaveChangesAsync();
        const string message = "Frock wapas lagao";
        _model[message] = new TurnAction { Action = TurnAction.RestoreProduct, Products = new List<AiNewProduct> { new() { Name = "Frock" } } };

        await type(message);
        await type("yes");

        Assert.True((await db.Products.AsNoTracking().SingleAsync(p => p.Id == plain.Id)).IsActive);
        Assert.False((await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Frock Blue")).IsActive);
    }

    [Fact]
    public async Task AModelCustomerEdit_AfterYes_UpdatesTheCustomerAsked_NotWhoeverNowHasThatName()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string message = "Bilal ka number ab 03001112222 kar do";
        _model[message] = new TurnAction { Action = TurnAction.EditCustomer, CustomerName = "Bilal", Field = "phone", Value = "03001112222" };
        await type(message);
        // While the question is open, the asked customer is renamed and another customer takes the name.
        var seller = await db.Sellers.SingleAsync();
        (await db.Customers.SingleAsync(c => c.Id == _bilalId)).Name = "Bilal Old";
        var namesake = new Customer { SellerId = seller.Id, Name = "Bilal Ahmed", Phone = "03330000000" };
        db.Customers.Add(namesake);
        await db.SaveChangesAsync();

        await type("yes");

        Assert.Equal("03001112222", (await db.Customers.AsNoTracking().SingleAsync(c => c.Id == _bilalId)).Phone);
        Assert.Equal("03330000000", (await db.Customers.AsNoTracking().SingleAsync(c => c.Id == namesake.Id)).Phone);
    }

    [Fact]
    public async Task AModelCustomerEdit_ForAnUnknownName_IsRefusedBeforeAskingYes_NothingIsUpdatedByName()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string message = "Zainab ka number ab 03001112222 kar do";
        _model[message] = new TurnAction { Action = TurnAction.EditCustomer, CustomerName = "Zainab", Field = "phone", Value = "03001112222" };

        await type(message);

        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);   // no YES question was opened
        Assert.Contains(_sent, m => m.Contains("Zainab") && m.Contains("nahi mila"));
        Assert.DoesNotContain(await db.Customers.AsNoTracking().ToListAsync(), c => c.Phone == "03001112222");
    }

    [Fact]
    public async Task ATypedYesWord_IsTheAnswer_NotParked()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var saraOrder = await WaitForShippedYesAsync(db);

        await type("haan");

        Assert.DoesNotContain(_sent, m => m.StartsWith(MessageTemplates.Get("park.001", "").Split('\n')[0]));
        Assert.Equal(OrderStatus.Shipped, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == saraOrder)).Status);
    }

    /// <summary>The bot waits for a 1 / 2 pick ("which order?"), asked <paramref name="askedMinutesAgo"/> minutes ago.</summary>
    private async Task WaitForPickAsync(AppDbContext db, int askedMinutesAgo)
    {
        var session = await db.Sessions.SingleAsync();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.ClarificationOptions = new List<string> { "Sara Khan ka order", "Bilal Ahmed ka order" };
        ctx.PickAskedAt = DateTime.UtcNow.AddMinutes(-askedMinutesAgo);
        session.ContextJson = ctx.ToJson();
        session.State = ConversationState.AwaitingClarificationChoice;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ANewVoiceRequest_WhileAPickQuestionIsOpen_IsKept_AndTheOptionsAreShownAgain()
    {
        var (db, _, speak) = await ShopAsync();
        using var _db = db;
        await WaitForPickAsync(db, askedMinutesAgo: 1);
        const string note = "acha suno Bilal ka number ab 03001112222 kar do";
        _model[note] = new TurnAction { Action = TurnAction.EditCustomer, CustomerName = "Bilal", Field = "phone", Value = "03001112222" };

        await speak(note);

        Assert.Contains(_sent, m => m.StartsWith(MessageTemplates.Get("park.001", "").Split('\n')[0]));
        // The open question comes back in the same bubble as the note, with its options and a Cancel row (no second message).
        Assert.Single(_sent, m => m.StartsWith(MessageTemplates.Get("park.001", "").Split('\n')[0]));
        Assert.Contains(_sent, m => m.Contains("1 se ") && m.Contains("❌ Cancel"));
        Assert.Equal(ConversationState.AwaitingClarificationChoice, (await db.Sessions.AsNoTracking().SingleAsync()).State);
    }

    [Fact]
    public async Task APickQuestionOlderThanThirtyMinutes_IsDropped_SoANewVoiceRequestRunsInsteadOfBeingParked()
    {
        var (db, _, speak) = await ShopAsync();
        using var _db = db;
        await WaitForPickAsync(db, askedMinutesAgo: 31);
        const string note = "acha suno Bilal ka number ab 03001112222 kar do";
        _model[note] = new TurnAction { Action = TurnAction.EditCustomer, CustomerName = "Bilal", Field = "phone", Value = "03001112222" };

        await speak(note);

        Assert.DoesNotContain(_sent, m => m.StartsWith(MessageTemplates.Get("park.001", "").Split('\n')[0]));
        Assert.Contains(_sent, m => m.Contains("Bilal Ahmed") && m.Contains("03001112222"));   // the request itself ran: it asks its YES
        var ctx = SessionContextData.FromJson((await db.Sessions.AsNoTracking().SingleAsync()).ContextJson);
        Assert.Null(ctx.ClarificationOptions);
        Assert.Null(ctx.PickAskedAt);
    }

    [Theory]
    [InlineData("haan", true)]
    [InlineData("nahi", true)]
    [InlineData("2", true)]
    [InlineData("doosra wala", true)]
    [InlineData("acha suno Bilal ka number ab 03001112222 kar do", false)]
    [InlineData("Sara ko do shirt aur bhejni hain", false)]
    public void AShortReplyIsAnAnswer_ASentenceIsANewRequest(string message, bool answer) =>
        Assert.Equal(answer, ConversationEngine.LooksLikeAnswer(message));

    [Fact]
    public async Task APickQuestionOlderThanThirtyMinutes_TakesTheStaleParkedRequestsWithIt_AndTheNewMessageRunsAlone()
    {
        var (db, _, speak) = await ShopAsync();
        using var _db = db;
        await WaitForPickAsync(db, askedMinutesAgo: 31);
        var session = await db.Sessions.SingleAsync();
        var stale = SessionContextData.FromJson(session.ContextJson);
        stale.ModelQueue.Add(new QueuedModelTurn(
            new TurnAction { Action = TurnAction.EditCustomer, CustomerName = "Sara", Field = "phone", Value = "03009998888" }, "Sara ka number badlo"));
        session.ContextJson = stale.ToJson();
        await db.SaveChangesAsync();
        const string note = "acha suno Bilal ka number ab 03001112222 kar do";
        _model[note] = new TurnAction { Action = TurnAction.EditCustomer, CustomerName = "Bilal", Field = "phone", Value = "03001112222" };

        await speak(note);

        Assert.Contains(_sent, m => m.Contains("Bilal Ahmed") && m.Contains("03001112222"));
        Assert.DoesNotContain(_sent, m => m.Contains("03009998888"));
        Assert.Empty(SessionContextData.FromJson((await db.Sessions.AsNoTracking().SingleAsync()).ContextJson).ModelQueue);
    }

    [Theory]
    [InlineData("order chaar cancel mat karna", true)]
    [InlineData("order 4 cancel nahi karna", true)]
    [InlineData("order 4 cancel mat karo", true)]
    [InlineData("order 4 cancel karo", false)]
    [InlineData("order 4 mat karo", false)]   // no cancel word
    public void IsNegatedCancel_NeedsACancelWordAndAnExplicitDoNot(string said, bool expected) =>
        Assert.Equal(expected, ActionRisk.IsNegatedCancel(said));

    [Fact]
    public async Task ANegatedCancel_IsAcknowledgedInOneLine_AndNothingIsCancelled()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var saraOrder = await OrderOf(db, _saraId);
        var said = $"order {saraOrder} cancel mat karna";
        _model[said] = new TurnAction { Action = TurnAction.CancelOrder, OrderId = saraOrder };

        await type(said);

        Assert.Equal(new[] { MessageTemplates.Get("order-notes.cancel.kept", saraOrder) }, _sent);
        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);
        Assert.NotEqual(OrderStatus.Cancelled, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == saraOrder)).Status);
    }

    [Fact]
    public void SaidAdvanceAmount_LeavesOutTheTakenBackAmount()
    {
        Assert.Equal(4000m, ConversationEngine.SaidAdvanceAmount("paanch hazaar nahi, chaar hazaar ka advance"));
        Assert.Equal(1000m, ConversationEngine.SaidAdvanceAmount("2000 nahi, 1000 ka advance"));
        Assert.Null(ConversationEngine.SaidAdvanceAmount("chaar hazaar ka hisaab"));   // no "advance" word
    }

    [Fact]
    public async Task AnAdvanceWithNoOrderNamed_KeepsTheAmount_AndTheOrderPickedGetsIt()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var saraOrder = await OrderOf(db, _saraId);
        const string said = "2000 nahi, 1000 ka advance";
        _model[said] = new TurnAction { Action = TurnAction.Clarify, Question = "Kis order ka advance chahiye?" };

        await type(said);

        Assert.Contains(_sent, m => m.Contains("Kis order ka advance") && m.Contains("1,000"));
        var kept = SessionContextData.FromJson((await db.Sessions.AsNoTracking().SingleAsync()).ContextJson).PendingAdvance;
        Assert.Equal(1000m, kept?.Amount);

        _sent.Clear();
        await type($"#{saraOrder}");

        Assert.Contains(_sent, m => m.Contains("1,000"));   // the kept amount was applied: no second "how much?"
        Assert.Null(SessionContextData.FromJson((await db.Sessions.AsNoTracking().SingleAsync()).ContextJson).PendingAdvance);
    }

    [Fact]
    public async Task ABareYes_ToAnExpiredDraft_GetsOnlyTheExpiryNotice_NotSmallTalkOrAQuickActionsCard()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var session = await db.Sessions.SingleAsync();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.PendingOrder = new PendingOrderData { CustomerName = "Ayesha", Phone = "03001112222", Items = { new PendingOrderItemData { ProductName = "Shirt", Quantity = 1, UnitPrice = 1800 } } };
        session.ContextJson = ctx.ToJson();
        session.State = ConversationState.AwaitingOrderConfirmation;
        session.UpdatedAt = DateTime.UtcNow.AddHours(-3);
        await db.SaveChangesAsync();

        await type("yes");

        Assert.Equal(new[] { MessageTemplates.Get("order-flow.draftexpired") }, _sent);
        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);
        Assert.Empty(await db.Orders.AsNoTracking().Where(o => o.Customer!.Name == "Ayesha").ToListAsync());
    }

    [Fact]
    public async Task TappingKuchAur_ReturnsToIdle_WithAWarmLine_NotTheDidNotUnderstandError()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var session = await db.Sessions.SingleAsync();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.ActionChoice = new ActionChoiceData
        {
            Message = "kuch karna hai",
            Options = new List<ActionChoiceOption>
            {
                new() { Action = TurnAction.CancelOrder, Label = "Cancel karein", Score = 5 },
                new() { Action = "none", Label = ConversationEngine.ActionNoneLabel },
            },
        };
        ctx.ClarificationOptions = new List<string> { "Cancel karein", ConversationEngine.ActionNoneLabel };
        session.ContextJson = ctx.ToJson();
        session.State = ConversationState.AwaitingClarificationChoice;
        await db.SaveChangesAsync();

        await type(ConversationEngine.ActionNoneLabel);

        var reply = Assert.Single(_sent);
        Assert.StartsWith("Theek hai. Barae meherbani bol kar ya likh kar batayein", reply);
        Assert.DoesNotContain("samajh nahi aayi", reply);
        var after = await db.Sessions.AsNoTracking().SingleAsync();
        Assert.Equal(ConversationState.Idle, after.State);
        Assert.Null(SessionContextData.FromJson(after.ContextJson).ActionChoice);
    }

    [Theory]
    [InlineData("بیگ", "\u2068بیگ\u2069")]
    [InlineData("Shirt", "Shirt")]   // Latin names are left alone
    [InlineData("\u2068بیگ\u2069", "\u2068بیگ\u2069")]   // already isolated: not wrapped twice
    [InlineData("", "")]
    public void Isolate_WrapsOnlyUrduScriptNames(string name, string expected) =>
        Assert.Equal(expected, OrderTrackerBot.Application.Formatting.Formatters.Isolate(name));

    [Fact]
    public async Task TheStockList_IsolatesAnUrduProductName_SoTheCountStaysBesideIt()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var seller = await db.Sellers.SingleAsync();
        db.Products.Add(new Product { SellerId = seller.Id, Name = "بیگ", Price = 900, StockQty = 5 });
        await db.SaveChangesAsync();

        await type("stock");

        Assert.Contains(_sent, m => m.Contains("\u2068بیگ\u2069: 5"));
    }

    [Theory]
    [InlineData("Stock dekhna")]
    [InlineData("stock dikhao")]
    [InlineData("stock check")]
    public void StockViewPhrases_ParseAsTheStockCommand_NotTheCatalog(string text)
    {
        var parsed = CommandParser.TryParse(text);
        Assert.Equal(CommandKind.Stock, parsed?.Kind);
        Assert.Null(parsed!.Text);
    }

    [Fact]
    public async Task TypedStockDekhna_OpensTheStockSummary_NotTheCatalog()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var seller = await db.Sellers.SingleAsync();
        db.Products.Add(new Product { SellerId = seller.Id, Name = "Bag", Price = 900, StockQty = 5 });
        await db.SaveChangesAsync();

        await type("stock");
        var viaStock = string.Join("\n", _sent);
        _sent.Clear();
        await type("Stock dekhna");
        var viaDekhna = string.Join("\n", _sent);

        Assert.Contains("Bag: 5", viaDekhna);
        Assert.DoesNotContain("Catalog", viaDekhna);
        Assert.Equal(viaStock, viaDekhna);
    }

    // ----- Spoken summaries -----

    [Fact]
    public void AShortReply_IsReadInFull_WithoutEmoji()
    {
        Assert.Equal("Order #3 save ho gaya.\nShukriya!", ConversationEngine.SpokenVersion("✅ Order #3 *save* ho gaya.\n🙏 Shukriya!"));
    }

    [Fact]
    public void AList_IsSummedUp_WithoutEmojiOrFormatting()
    {
        var text = "❓ *Kaun sa order* cancel karna hai? Neeche se chunein 👇\n\n" +
                   string.Join("\n", Enumerable.Range(1, 6).Select(i => $"{i}️⃣ #{i} Customer {i} — 1 Shirt, 2 Stole, 1 Lawn Suit (pending, Rs.4,000)"));

        var spoken = ConversationEngine.SpokenVersion(text);

        Assert.Equal(MessageTemplates.Get("spoken.list", "Kaun sa order cancel karna hai? Neeche se chunein", 6), spoken);
        Assert.DoesNotContain("❓", spoken);
        Assert.DoesNotContain("*", spoken);
    }

    [Fact]
    public void ALongReplyWithoutAList_GetsItsFirstLine_AndAPointerToTheText()
    {
        var text = "📊 Aaj ka hisaab: 12 orders, Rs.45,000 ki sale.\n" + string.Join("\n", Enumerable.Repeat("Tafseel ki ek lambi line jo text mein rehni chahiye aur parhi nahi jaye gi.", 6));

        Assert.Equal(MessageTemplates.Get("spoken.more", "Aaj ka hisaab: 12 orders, Rs.45,000 ki sale."), ConversationEngine.SpokenVersion(text));
    }

    [Fact]
    public async Task AVoiceNote_ThatGetsAListOfChoices_AlsoGetsASpokenSummary()
    {
        var (db, _, speak) = await ShopAsync();
        using var _db = db;
        const string note = "ek order cancel karna hai please";
        _model[note] = new TurnAction { Action = TurnAction.CancelOrder };

        await speak(note);

        // Two choices are short enough to read in full; a longer list is summed up (AList_IsSummedUp_WithoutEmojiOrFormatting).
        var said = Assert.Single(_spoken);
        Assert.StartsWith("Kaun sa order cancel karna hai?", said);
        Assert.Contains("Bilal Ahmed", said);
        Assert.Contains("Sara Khan", said);
        Assert.DoesNotContain("❓", said);
    }

    // ----- A "nahi / mat" in the message holds a write that would run without a YES -----

    private const string NegatedStock = "shirt 5 aur nahi aayi";
    private static TurnAction ShirtStock() => new() { Action = TurnAction.AddStock, Products = { new AiNewProduct { Name = "Shirt", Stock = 5 } } };
    private static async Task<int?> ShirtStockAsync(AppDbContext db) => (await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Shirt")).StockQty;

    [Fact]
    public async Task AStockWrite_FromAMessageThatSaysNahi_WaitsForYes_ThenRuns()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        _model[NegatedStock] = ShirtStock();

        await type(NegatedStock);
        Assert.Null(await ShirtStockAsync(db));   // nothing changed yet
        Assert.Contains(_sent, m => m == MessageTemplates.Get("model-held.001", "Stock barhayein (Shirt x 5)"));
        Assert.Equal(ConversationState.AwaitingModelStatusConfirmation, (await db.Sessions.AsNoTracking().SingleAsync()).State);

        await type("yes");
        Assert.Equal(5, await ShirtStockAsync(db));
    }

    [Fact]
    public async Task AStockWrite_FromAMessageThatSaysNahi_AnsweredNo_ChangesNothing()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        _model[NegatedStock] = ShirtStock();

        await type(NegatedStock);
        await type("no");

        Assert.Null(await ShirtStockAsync(db));
        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);
    }

    [Fact]
    public async Task ATotalStockReturnedAsASecondStep_BelongsToTheNewProduct()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string message = "naya kurta 1800 ka, total 15";
        var action = new TurnAction { Action = TurnAction.AddProduct, Products = { new AiNewProduct { Name = "Kurta", Price = 1800 } } };
        action.Also.Add(new TurnAction { Action = TurnAction.AddStock, Products = { new AiNewProduct { Name = "Kurta", Stock = 15 } } });
        _model[message] = action;

        await type(message);

        Assert.DoesNotContain(_sent, m => m == MessageTemplates.Get("commands.026", "Kurta"));
        Assert.Equal(15, (await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Kurta")).StockQty);
    }

    [Fact]
    public async Task ANewProductInSeveralVariants_SaysTheTotalStockIsNotSplit_AndSavesWithOneReply()
    {
        _confirmProducts = true;
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string message = "kurta gents, small medium, safaid aur kaala, 1800, total 15";
        var action = new TurnAction { Action = TurnAction.AddProduct, Products = { new AiNewProduct
            { Name = "Kurta", Price = 1800, Sizes = { "small", "medium" }, Colors = { "safaid", "kaala" } } } };
        action.Also.Add(new TurnAction { Action = TurnAction.AddStock, Products = { new AiNewProduct { Name = "Kurta", Stock = 15 } } });
        _model[message] = action;

        await type(message);
        Assert.DoesNotContain(_sent, m => m == MessageTemplates.Get("commands.026", "Kurta"));
        var note = Assert.Single(_sent, m => m.Contains("total stock 15"));

        var before = _sent.Count;
        await type("yes");
        var kurtas = await db.Products.AsNoTracking().Where(p => p.Name == "Kurta").ToListAsync();
        Assert.Equal(4, kurtas.Count);
        Assert.Contains("Variants (4)", Assert.Single(_sent.Skip(before), m => m.Contains("Kurta")));

        // The line the note tells the seller to type sets that variant's stock.
        var line = System.Text.RegularExpressions.Regex.Match(note, "\"(stock [^\"]+)\"").Groups[1].Value;
        await type(line);
        Assert.Equal(5, Assert.Single(await db.Products.AsNoTracking().Where(p => p.Name == "Kurta" && p.StockQty != null).ToListAsync()).StockQty);
    }

    [Fact]
    public async Task TwoHeldWritesFromOneMessage_EachAskNamingTheirItem()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string message = "shirt 5 aur nahi aayi, stole 500 ka bhi jodo";
        var action = ShirtStock();
        action.Also.Add(new TurnAction { Action = TurnAction.AddProduct, Products = { new AiNewProduct { Name = "Stole", Price = 500 } } });
        _model[message] = action;

        await type(message);
        await type("yes");
        await type("no");

        Assert.Contains(_sent, m => m.Contains("(Shirt x 5)"));
        Assert.Contains(_sent, m => m.Contains("(Stole, Price Rs.500)"));
        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);
        Assert.False(await db.Products.AnyAsync(p => p.Name == "Stole"));
    }

    // ----- Number repair runs before the held question: the seller approves the figures that are saved -----

    private const string NegatedLawnSuit = "lawn suit bhi daal do, bees jorray aaye hain, chabbees sau ka ek para, saintees sau nahi, paintees sau mein bechna hai";
    private static TurnAction MisreadLawnSuit() => new() { Action = TurnAction.AddProduct, Products = { new AiNewProduct { Name = "Lawn Suit", Price = 500, Stock = 20 } } };

    [Fact]
    public async Task AHeldNewProduct_AsksWithTheRepairedFigures_AndYesSavesThemOnce()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        _model[NegatedLawnSuit] = MisreadLawnSuit();

        await type(NegatedLawnSuit);
        Assert.Contains(_sent, m => m == MessageTemplates.Get("model-held.001", "Naya product (Lawn Suit x 20, Price Rs.3,500, Cost Rs.2,600)"));
        Assert.False(await db.Products.AnyAsync(p => p.Name == "Lawn Suit"));

        await type("yes");
        await type("yes");
        var saved = await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Lawn Suit");
        Assert.Equal((3500m, 2600m, 20), (saved.Price, saved.CostPrice, saved.StockQty));
    }

    [Fact]
    public async Task AHeldNewProduct_AnsweredNo_SavesNothing()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        _model[NegatedLawnSuit] = MisreadLawnSuit();

        await type(NegatedLawnSuit);
        await type("no");

        Assert.False(await db.Products.AnyAsync(p => p.Name == "Lawn Suit"));
    }

    // Live 10:06 PM: "pehle product ko save karna hai" (no figure said) was answered "saaf nahi mili: 1200", a price the model had made up.
    [Fact]
    public async Task ASentenceWithNoFigure_NeverEchoesAFigureTheModelMadeUp_AndExplainsHowToAddAProduct()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string message = "پہلے پروڈکٹ کو سیو کرنا ہے";
        _model[message] = new TurnAction { Action = TurnAction.AddProduct, Products = { new AiNewProduct { Name = "Cotton Suit", Price = 1200 } } };

        await type(message);

        Assert.DoesNotContain(_sent, m => m.Contains("1200") || m.Contains("saaf nahi mili:"));
        Assert.Contains(_sent, m => m.StartsWith("Abhi koi product draft mein nahi hai."));
        Assert.False(await db.Products.AnyAsync(p => p.Name == "Cotton Suit"));
    }

    [Fact]
    public async Task SaveThatProduct_WithNoCardOpen_ShowsTheProductTypedEarlier_ForSaveOrCancel()
    {
        _confirmProducts = true; // the typed line must wait on a Save card (and be cancelled), not be saved straight away
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string typed = "Cotton Suit - 2400";
        const string ask = "پہلے پروڈکٹ کو سیو کرنا ہے";
        _model[ask] = new TurnAction { Action = TurnAction.AddProduct, Products = { new AiNewProduct { Name = "Cotton Suit", Price = 1200 } } };

        await type(typed);
        await type("cancel");
        _sent.Clear();
        await type(ask);

        Assert.DoesNotContain(_sent, m => m.Contains("1200") || m.StartsWith("Abhi koi product draft mein nahi hai."));
        Assert.Contains(_sent, m => m.Contains("Cotton Suit") && m.Contains("2,400"));
        Assert.False(await db.Products.AnyAsync(p => p.Name == "Cotton Suit"));
    }

    [Fact]
    public async Task AFigureThatCannotBeRepaired_IsAskedAbout_NotOfferedForYes()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string message = "udhaar nahi, lawn suit daal do, chabbees sau aur paintees sau";
        _model[message] = MisreadLawnSuit();

        await type(message);

        Assert.Contains(_sent, m => m == MessageTemplates.Get("model-amount.001", "500"));
        Assert.DoesNotContain(_sent, m => m.Contains("Naya product ("));
        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);
        Assert.False(await db.Products.AnyAsync(p => p.Name == "Lawn Suit"));
    }

    [Fact]
    public async Task AHeldCartonProduct_AsksWithThePerPieceFigure_AndYesSavesIt()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string message = "juice ka carton 12 ka, 600 mein bechta hun, udhaar nahi";
        _model[message] = new TurnAction { Action = TurnAction.AddProduct, Products = { new AiNewProduct { Name = "Juice", PackName = "carton", PackQty = 12, PackPrice = 600 } } };

        await type(message);
        Assert.Contains(_sent, m => m.Contains("Price Rs.50)"));

        await type("yes");
        Assert.Equal(50m, (await db.Products.AsNoTracking().SingleAsync(p => p.Name == "Juice")).Price);
    }

    [Fact]
    public async Task AStockWrite_WithoutANegation_AsksOnceForYes_ThenRuns()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string message = "shirt 5 aur aa gayi";
        _model[message] = ShirtStock();

        await type(message);
        Assert.Null(await ShirtStockAsync(db));   // waits for YES, with the old and new stock shown
        await type("yes");

        Assert.Equal(5, await ShirtStockAsync(db));
        Assert.DoesNotContain(_sent, m => m.Contains("Stock barhayein"));
    }

    [Theory]
    [InlineData("cancel mat karna", true)]
    [InlineData("frock 5 aur nahi aayi", true)]
    [InlineData("don't add it", true)]
    [InlineData("یہ آرڈر نہیں بھیجنا", true)]
    [InlineData("nai frock 1500 ki", false)]          // "nai" is also "new"
    [InlineData("frock ki قیمت 1500", false)]         // "مت" inside "قیمت" is not a word
    [InlineData("sorry, frock 5 aur aa gayi", false)]
    [InlineData("frock 5 aur aa gayi", false)]
    [InlineData("stole sarhay chay sau, tees adad, khareed abhi yaad nahi", false)]
    [InlineData("frock 1500 ki, cost pata nahi", false)]
    [InlineData("frock 1500 ki, kharid nahi maloom", false)]
    [InlineData("دوپٹہ 650 کا، خرید یاد نہیں", false)]
    [InlineData("kharid yaad nahi, aur frock mat jodna", true)]   // another "no" in the same message still counts
    [InlineData("frock 5 aayi ya nahi pata nahi", true)]
    [InlineData("Naya customer Munir add karo, number nahi hai", false)]
    [InlineData("customer Munir add karo, phone nahi", false)]
    [InlineData("customer Munir add karo, address nahi hai", false)]
    [InlineData("customer Munir add karo ابھی نمبر نہیں", false)]
    [InlineData("customer Munir add nahi karna", true)]
    [InlineData("customer Munir add mat karna, number nahi hai", true)]
    [InlineData("number nahi badalna", true)]
    [InlineData("order cancel mat karo", true)]
    [InlineData("rehne do, nahi", true)]
    public void SaysNo_MatchesWholeNegationWordsOnly(string message, bool expected) => Assert.Equal(expected, ActionRisk.SaysNo(message));

    // ----- An open model YES / NO expires after 10 minutes -----

    private async Task<int> WaitForShippedYesAskedAsync(AppDbContext db, int askedMinutesAgo)
    {
        var saraOrder = await WaitForShippedYesAsync(db);
        var session = await db.Sessions.SingleAsync();
        var ctx = SessionContextData.FromJson(session.ContextJson);
        ctx.ModelConfirmAskedAt = DateTime.UtcNow.AddMinutes(-askedMinutesAgo);
        session.ContextJson = ctx.ToJson();
        await db.SaveChangesAsync();
        return saraOrder;
    }

    [Fact]
    public async Task AYes_ToAModelQuestionOlderThanTenMinutes_ChangesNothing()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var saraOrder = await WaitForShippedYesAskedAsync(db, askedMinutesAgo: 11);

        await type("yes");

        Assert.NotEqual(OrderStatus.Shipped, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == saraOrder)).Status);
        Assert.Contains(_sent, m => m == MessageTemplates.Get("model-confirm.expired"));
        var session = await db.Sessions.AsNoTracking().SingleAsync();
        Assert.Equal(ConversationState.Idle, session.State);
        var ctx = SessionContextData.FromJson(session.ContextJson);
        Assert.Null(ctx.ModelStatusOrderId);
        Assert.Null(ctx.ModelConfirmAskedAt);
    }

    [Fact]
    public async Task AYes_ToAModelQuestionWithinTenMinutes_StillRuns()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        var saraOrder = await WaitForShippedYesAskedAsync(db, askedMinutesAgo: 5);

        await type("yes");

        Assert.Equal(OrderStatus.Shipped, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == saraOrder)).Status);
        Assert.DoesNotContain(_sent, m => m == MessageTemplates.Get("model-confirm.expired"));
    }

    [Fact]
    public async Task ANewRequest_AfterAModelQuestionExpired_IsNotAskedToBeSentAgain()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        await WaitForShippedYesAskedAsync(db, askedMinutesAgo: 11);
        _model["shirt 5 aur aa gayi"] = ShirtStock();

        await type("shirt 5 aur aa gayi");

        Assert.Contains(_sent, m => m == MessageTemplates.Get("model-confirm.dropped"));
        Assert.DoesNotContain(_sent, m => m == MessageTemplates.Get("model-confirm.expired"));
        await type("yes");   // a restock waits for YES, with the old and new stock shown
        Assert.Equal(5, await ShirtStockAsync(db));
    }

    [Fact]
    public async Task ChatOlderThanAQuestionCanLive_IsNotGivenToTheModelAsRecent()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        db.MessageLogs.AddRange(
            new MessageLog { Phone = Phone, Direction = "inbound", RawText = "purani baat shirt rate", CreatedAt = DateTime.UtcNow.AddMinutes(-11) },
            new MessageLog { Phone = Phone, Direction = "inbound", RawText = "abhi ki baat", CreatedAt = DateTime.UtcNow.AddMinutes(-2) });
        await db.SaveChangesAsync();

        await type("peshawari chappal bhi rakhi hai ab");

        var chat = string.Join('|', _contexts[0].RecentExchanges);
        Assert.Contains("abhi ki baat", chat);
        Assert.DoesNotContain("purani baat", chat);
    }

    [Fact]
    public async Task AnEarlierQuestion_TheModelCopiesFromTheChat_IsNotAskedAgain()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        const string old = "Kya aap is stole ka rate badalna chahte hain?";
        db.MessageLogs.Add(new MessageLog { Phone = Phone, Direction = "outbound", RawText = MessageTemplates.Get("model-first.clarify", old) });
        await db.SaveChangesAsync();
        var reply = new TurnAction { Action = TurnAction.Clarify, Question = old };
        reply.Also.Add(ShirtStock());
        _model["shirt 5 aur aa gayi"] = reply;

        await type("shirt 5 aur aa gayi");
        await type("yes");

        Assert.Equal(5, await ShirtStockAsync(db));
        Assert.DoesNotContain(_sent, m => m.Contains(old));
    }

    [Fact]
    public async Task AModelQuestion_GetsItsAskedTime_WhenItIsOpened()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        _model[NegatedStock] = ShirtStock();

        await type(NegatedStock);

        var ctx = SessionContextData.FromJson((await db.Sessions.AsNoTracking().SingleAsync()).ContextJson);
        Assert.NotNull(ctx.ModelConfirmAskedAt);
    }

    [Fact]
    public async Task ALooseRuleSentence_WhileAYesIsOpen_IsReadByTheModel_NotAsNo()
    {
        var (db, type, _) = await ShopAsync();
        using var _db = db;
        await WaitForShippedYesAsync(db);
        const string message = "Sara Khan ka order dikhao";
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.False(ConversationEngine.IsExactCommand(message));   // a loose rule, not exact syntax
        _model[message] = new TurnAction { Action = TurnAction.ShowOrder, CustomerName = "Sara Khan" };

        await type(message);

        Assert.Single(_contexts);
        Assert.Equal(ConversationState.AwaitingModelStatusConfirmation, (await db.Sessions.AsNoTracking().SingleAsync()).State);
    }
}

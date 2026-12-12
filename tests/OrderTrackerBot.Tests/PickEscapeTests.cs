using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Intents;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

// Scored choice: the model says how sure it is (0 to 10). Not sure, or two actions close: the bot asks which one with taps instead of running a guess;
// a tap runs the model again with that action confirmed. Money written from a loose sentence waits for YES. The model's answers are scripted.
public class PickEscapeTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private TurnAction? _action;
    private int _interpreted;

    public void Dispose() => _dbFactory.Dispose();

    private async Task<(AppDbContext Db, Func<string, Task> Type)> ShopAsync(bool unsavedDraft = false)
    {
        var db = _dbFactory.CreateContext();
        var ctx = new SessionContextData { ClarificationOptions = new List<string> { "Ali Khan", "Ali Raza" } };
        if (unsavedDraft) ctx.PendingOrder = new PendingOrderData { CustomerName = "Sara" };
        db.Sellers.Add(new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", BusinessType = "Clothing", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.AwaitingClarificationChoice, ContextJson = ctx.ToJson() } });
        await db.SaveChangesAsync();

        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        var older = new Mock<IAiOrderAssistant>();
        older.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TurnContext _, string _, AiImageInput? _, CancellationToken _) => { _interpreted++; return _action; });
        var features = new FeatureOptions { ModelFirst = "on", MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false };
        return (db, async text => await new ConversationEngine(db, older.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), features: features, turn: turn.Object)
            .HandleIncomingMessageAsync(Phone, text, default));
    }

    [Fact]
    public async Task AMisspeltRequest_AtTheCustomerPick_LeavesThePick_AndRunsTheModelsIntent()
    {
        var (db, type) = await ShopAsync();
        using var _ = db;
        _action = new TurnAction { Action = TurnAction.ShowOrders, Score = 10 };

        await type("purnah orders");

        Assert.Equal(1, _interpreted);
        var session = await db.Sessions.AsNoTracking().SingleAsync();
        Assert.Equal(ConversationState.Idle, session.State);
        Assert.Null(SessionContextData.FromJson(session.ContextJson).ClarificationOptions);
        Assert.DoesNotContain(_sent, m => m.Contains("samajh nahi aaya"));
    }

    [Theory]
    [InlineData("Ali", TurnAction.ShowCustomer, false)]                 // one word: the answer to "Customer chunein"
    [InlineData("purnah orders", TurnAction.ShowOrders, true)]
    [InlineData("stock dekhna", TurnAction.ShowCatalog, true)]
    [InlineData("Ali Khan wala", TurnAction.ProvideField, false)]       // an answer, run by the pick itself
    public void OnlyAMultiWordRequest_LeavesTheCustomerPick(string message, string action, bool leaves)
    {
        var seller = new Seller { WhatsAppPhoneNumber = Phone, OnboardingComplete = true };
        var ctx = new SessionContextData();
        Assert.Equal(leaves, ConversationEngine.LeavesPickForRequest(seller, ConversationState.AwaitingClarificationChoice, ctx,
            new TurnAction { Action = action, Score = 10 }, message));
    }

    [Fact]
    public void ADraftOrAnotherState_KeepsTheQuestion()
    {
        var seller = new Seller { WhatsAppPhoneNumber = Phone, OnboardingComplete = true };
        var request = new TurnAction { Action = TurnAction.ShowOrders, Score = 10 };
        Assert.False(ConversationEngine.LeavesPickForRequest(seller, ConversationState.AwaitingClarificationChoice,
            new SessionContextData { PendingOrder = new PendingOrderData() }, request, "purnah orders"));
        Assert.False(ConversationEngine.LeavesPickForRequest(seller, ConversationState.AwaitingOrderMissingFields, new SessionContextData(), request, "purnah orders"));
    }

    [Theory]
    [InlineData(ConversationState.AwaitingOrderMissingFields, true)]
    [InlineData(ConversationState.AwaitingCustomFieldChoice, true)]
    [InlineData(ConversationState.AwaitingOrderEdit, false)]            // verbatim text
    [InlineData(ConversationState.AwaitingCancelConfirmation, false)]   // yes / no steps park instead
    [InlineData(ConversationState.OnboardingBusinessName, false)]       // the shop name is not a command
    [InlineData(ConversationState.Idle, false)]
    public void ASwitchReading_LeavesAnyOpenQuestion_ExceptTheProtectedOnes(ConversationState state, bool expected)
    {
        var seller = new Seller { WhatsAppPhoneNumber = Phone, OnboardingComplete = state != ConversationState.OnboardingBusinessName };
        var action = new TurnAction { Action = TurnAction.ShowOrders, Disposition = TurnAction.SwitchOrEscape, Score = 10 };
        Assert.Equal(expected, ConversationEngine.IsSwitchRequest(seller, state, new SessionContextData(), action));
    }

    [Fact]
    public void WithoutASwitchReading_OrForADraftOwnAction_NothingIsLeft()
    {
        var seller = new Seller { WhatsAppPhoneNumber = Phone, OnboardingComplete = true };
        var state = ConversationState.AwaitingOrderMissingFields;
        Assert.False(ConversationEngine.IsSwitchRequest(seller, state, new SessionContextData(),
            new TurnAction { Action = TurnAction.ShowOrders, Disposition = TurnAction.AnswerOpenPrompt, Score = 10 }));
        Assert.False(ConversationEngine.IsSwitchRequest(seller, state, new SessionContextData(),
            new TurnAction { Action = TurnAction.CreateOrder, Disposition = TurnAction.SwitchOrEscape, Score = 10 }));
    }

    [Fact]
    public async Task ASwitchReading_WithAnUnsavedDraft_AsksFinishOrDiscard_AndKeepsTheDraft()
    {
        var (db, type) = await ShopAsync(unsavedDraft: true);
        using var _ = db;
        var session = await db.Sessions.SingleAsync();
        session.State = ConversationState.AwaitingOrderMissingFields;
        await db.SaveChangesAsync();
        _action = new TurnAction { Action = TurnAction.ShowOrders, Disposition = TurnAction.SwitchOrEscape, Score = 10 };

        await type("purnah orders dikhao");

        var ctx = SessionContextData.FromJson((await db.Sessions.AsNoTracking().SingleAsync()).ContextJson);
        Assert.NotNull(ctx.PendingOrder);
        Assert.NotNull(ctx.ClashRequest);
        Assert.Contains(_sent, m => m.Contains("Nayi request"));
    }

    [Fact]
    public async Task AnUnsavedDraft_IsNeverLeftOnAModelsReading()
    {
        var (db, type) = await ShopAsync(unsavedDraft: true);
        using var _ = db;
        _action = new TurnAction { Action = TurnAction.ShowOrders, Score = 10 };

        await type("purnah orders");

        var ctx = SessionContextData.FromJson((await db.Sessions.AsNoTracking().SingleAsync()).ContextJson);
        Assert.NotNull(ctx.PendingOrder);
    }
}

// Phase 3: Features:AiFirst sends free text to the interpreter before the keyword layers; taps and bare answers stay deterministic.
public class AiFirstRoutingTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private TurnAction? _action;
    private readonly List<string> _asked = new();

    public void Dispose() => _dbFactory.Dispose();

    private async Task<(AppDbContext Db, Func<string, Task> Type)> ShopAsync(string aiFirst, ConversationState state = ConversationState.Idle)
    {
        var db = _dbFactory.CreateContext();
        db.Sellers.Add(new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", BusinessType = "Clothing", OnboardingComplete = true,
            Session = new ConversationSession { State = state } });
        await db.SaveChangesAsync();
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        var older = new Mock<IAiOrderAssistant>();
        older.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TurnContext _, string text, AiImageInput? _, CancellationToken _) => { _asked.Add(text); return _action; });
        var features = new FeatureOptions { ModelFirst = "on", AiFirst = aiFirst, MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false };
        return (db, async text => await new ConversationEngine(db, older.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), features: features, turn: turn.Object)
            .HandleIncomingMessageAsync(Phone, text, default));
    }

    [Fact]
    public async Task ATypoedRequest_GoesToTheInterpreterFirst_AndRunsItsReading()
    {
        var (db, type) = await ShopAsync("on");
        using var _ = db;
        _action = new TurnAction { Action = TurnAction.ShowOrders, Period = "today", Score = 10 };

        await type("purnah orders");

        Assert.Equal(new[] { "purnah orders" }, _asked);
        Assert.NotEmpty(_sent);
    }

    [Theory]
    [InlineData("haan")]
    [InlineData("nahi")]
    [InlineData("2")]
    [InlineData("cancel")]
    [InlineData("✅ Save")]
    public void TapsAndBareAnswers_AreNotSentToTheInterpreterFirst(string text) =>
        Assert.True(ConversationEngine.IsDeterministicAnswer(text));

    [Theory]
    [InlineData("purnah orders")]
    [InlineData("Stock dekhna kya hai aaj")]
    [InlineData("order chaar cancel mat karna")]
    public void Sentences_AreSentToTheInterpreterFirst(string text) =>
        Assert.False(ConversationEngine.IsDeterministicAnswer(text));

    [Fact]
    public async Task WithTheFlagOff_TheKeywordLayersStayInFront()
    {
        var (db, type) = await ShopAsync("off");
        using var _ = db;
        _action = new TurnAction { Action = TurnAction.ShowOrders, Score = 10 };

        await type("orders today");

        Assert.Empty(_asked);
    }

    [Fact]
    public async Task WhenTheInterpreterIsDown_TheKeywordCommandStillRuns()
    {
        var (db, type) = await ShopAsync("on");
        using var _ = db;
        _action = null;

        await type("orders today");

        Assert.NotEmpty(_sent);
    }

    [Fact]
    public async Task TheSaleVerbOverride_DoesNotAnswerInPlaceOfTheModel_UnderAiFirst()
    {
        var (db, type) = await ShopAsync("on");
        using var _ = db;
        _action = null;

        await type("Lawn Suit bech diya Sara ko");

        var marker = MessageTemplates.Get("sale-record.001", "X").Split("X")[0];
        Assert.DoesNotContain(_sent, m => m.StartsWith(marker));
    }

    // ----- Phase 5: the five live phrasings, with the interpreter's reading scripted (these prove the routing, not the model) -----

    [Fact]
    public async Task PurnahOrders_OnTheCustomerPick_LeavesIt_AndOpensOrders()
    {
        var (db, type) = await ShopAsync("on", ConversationState.AwaitingClarificationChoice);
        using var _ = db;
        _action = new TurnAction { Action = TurnAction.ShowOrders, Period = "today", Score = 10 };

        await type("purnah orders");

        Assert.Equal(new[] { "purnah orders" }, _asked);
        Assert.Equal(ConversationState.Idle, (await db.Sessions.AsNoTracking().SingleAsync()).State);
        Assert.NotEmpty(_sent);
    }

    [Fact]
    public async Task StockDekhna_OpensTheStockView_NotTheCatalog()
    {
        var (db, type) = await ShopAsync("on");
        using var _ = db;
        var seller = await db.Sellers.SingleAsync();
        db.Products.Add(new Product { SellerId = seller.Id, Name = "Bag", Price = 900, StockQty = 5 });
        await db.SaveChangesAsync();

        await type("Stock dekhna");

        Assert.Contains(_sent, m => m.Contains("Bag: 5"));
    }

    [Fact]
    public async Task UrduSendVerbWithTodaysSummary_IsReadByTheModel_NotRunAsMarkShipped()
    {
        var (db, type) = await ShopAsync("on");
        using var _ = db;
        _action = new TurnAction { Action = TurnAction.ShowSummary, Period = "today", Score = 10 };

        await type("رات 11:58 پر آرڈر بھیجیں، today's summary");

        Assert.Single(_asked);
        Assert.DoesNotContain(_sent, m => m.Contains("nahi mila"));
        Assert.NotEmpty(_sent);
    }

    [Fact]
    public async Task SelfCorrectedQuantitiesAndASpokenPhone_ComeFromTheModelsItems()
    {
        var (db, type) = await ShopAsync("on");
        using var _ = db;
        _action = new TurnAction
        {
            Action = TurnAction.CreateOrder, Score = 10,
            Orders =
            {
                new AiOrderDraft
                {
                    CustomerName = "Ayesha", Phone = "03001112222",
                    Items = { new AiOrderItemDraft { ProductName = "lawn suit", Quantity = 2 }, new AiOrderItemDraft { ProductName = "shirt", Quantity = 2 } },
                },
            },
        };

        await type("Ayesha ka order, do lawn suit aur ek shirt, phone zero teen zero zero ek ek ek do do do do, nahi ek nahi do shirt");

        var pending = SessionContextData.FromJson((await db.Sessions.AsNoTracking().SingleAsync()).ContextJson).PendingOrder;
        Assert.NotNull(pending);
        Assert.Equal(new[] { 2, 2 }, pending!.Items.Select(i => i.Quantity));
        Assert.Contains("3001112222", pending.Phone);
    }

    [Fact]
    public async Task ANegatedCancel_IsAcknowledged_AndOrderFourIsNotTouched()
    {
        var (db, type) = await ShopAsync("on");
        using var _ = db;
        _action = new TurnAction { Action = TurnAction.CancelOrder, OrderId = 4, Score = 10 };

        await type("order chaar cancel mat karna");

        Assert.Contains(_sent, m => m == MessageTemplates.Get("order-notes.cancel.kept", 4));
    }
}

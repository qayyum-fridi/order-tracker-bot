using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

// Live bug: a complete order message got "Pakka nahi hua". Two causes: a stray status on create_order was looked up as an English word in the message,
// and the score gate asked about an order whose customer, phone and items were all extracted. The model's answers are scripted.
public class ClearOrderNoFallbackTests
{
    private const string Phone = "923009999999";
    private const string Message = "Sara ne 2 lawn suit mangwaye hain, 03001234567, House 5 Gulberg Lahore";

    private static TurnAction Order(bool inCatalog, int score, string? status = null, string? rootName = null,
        string phone = "03001234567", params ActionGuess[] alternatives) => new()
    {
        Action = TurnAction.CreateOrder, Score = score, Status = status, CustomerName = rootName, Alternatives = alternatives.ToList(),
        Orders = new()
        {
            new AiOrderDraft
            {
                CustomerName = "Sara", Phone = phone, Address = "House 5 Gulberg Lahore",
                Items = new() { new AiOrderItemDraft { ProductName = "lawn suit", Quantity = 2, MatchedCatalogProductName = inCatalog ? "lawn suit" : null, MatchConfidence = inCatalog ? 1 : null } },
            },
        },
    };

    private static async Task<(List<string> Sent, ConversationState State)> SendAsync(bool inCatalog, TurnAction answer)
    {
        using var factory = new TestDbContextFactory();
        using var db = factory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Shop", BusinessType = "Clothing", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        if (inCatalog)
        {
            db.Products.Add(new Product { SellerId = seller.Id, Name = "lawn suit", Price = 2500 });
            await db.SaveChangesAsync();
        }

        var sent = new List<string>();
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => sent.Add(b)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, b, _, _, _) => sent.Add(b)).Returns(Task.CompletedTask);
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>())).ReturnsAsync(answer);
        var older = new Mock<IAiOrderAssistant>();
        older.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });

        var engine = new ConversationEngine(db, older.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(),
            features: new FeatureOptions { ModelFirst = "on", MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false }, turn: turn.Object);
        await engine.HandleIncomingMessageAsync(Phone, Message, default);
        return (sent, seller.Session!.State);
    }

    public static TheoryData<bool, string> Variants()
    {
        var data = new TheoryData<bool, string>();
        foreach (var inCatalog in new[] { true, false })
            foreach (var variant in new[] { "sure", "stray status", "stray status and name", "score 8", "close clarify", "close read" })
                data.Add(inCatalog, variant);
        return data;
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task ACompleteOrder_GoesIntoTheOrderFlow_OnTheFirstTurn(bool inCatalog, string variant)
    {
        var answer = variant switch
        {
            "sure" => Order(inCatalog, 10),
            "stray status" => Order(inCatalog, 10, status: "pending"),
            "stray status and name" => Order(inCatalog, 9, status: "pending", rootName: "Sara"),
            "score 8" => Order(inCatalog, 8),
            "close clarify" => Order(inCatalog, 9, alternatives: new ActionGuess(TurnAction.Clarify, 8)),
            _ => Order(inCatalog, 9, alternatives: new ActionGuess(TurnAction.ShowCustomer, 8)),
        };

        var (sent, state) = await SendAsync(inCatalog, answer);

        Assert.DoesNotContain(sent, m => m.Contains("Yeh wazeh nahi ho saka"));
        Assert.DoesNotContain(sent, m => m == MessageTemplates.Get("model-first.pick"));
        if (inCatalog)
        {
            Assert.Contains(sent, m => m.StartsWith("📝 Confirm order:"));
            Assert.Equal(ConversationState.AwaitingOrderConfirmation, state);
        }
        else
        {
            Assert.Contains(sent, m => m.Contains("\"lawn suit\" aapke catalog mein nahi mila") && m.Contains("Naya product hai?"));
            Assert.Equal(ConversationState.AwaitingOrderMissingFields, state);
        }
    }

    [Fact]
    public async Task ACompleteOrder_WithACloseWrite_StillAsks()
    {
        var (sent, state) = await SendAsync(true, Order(true, 9, alternatives: new ActionGuess(TurnAction.EditOrder, 8)));

        Assert.Contains(sent, m => m == MessageTemplates.Get("model-first.pick"));
        Assert.Equal(ConversationState.AwaitingClarificationChoice, state);
    }

    [Fact]
    public async Task AnOrder_WhosePhoneIsNotInTheMessage_StillAsks()
    {
        var (sent, _) = await SendAsync(true, Order(true, 8, phone: "03219876543"));

        Assert.Contains(sent, m => m == MessageTemplates.Get("model-first.pick"));
    }

    [Fact]
    public async Task ACompleteOrder_BelowTheFloor_StillAsks()
    {
        var (sent, _) = await SendAsync(true, Order(true, 5));

        Assert.Contains(sent, m => m == MessageTemplates.Get("model-first.pick"));
    }

    [Fact]
    public async Task ACompleteOrder_WithAnUnsupportedRootArgument_StillAsks()
    {
        var (sent, _) = await SendAsync(true, Order(true, 10, rootName: "Bilal"));

        Assert.Contains(sent, m => m == MessageTemplates.Get("model-first.pick"));
    }

    [Theory]
    [InlineData("create_order", null)]
    [InlineData("show_orders", null)]
    [InlineData("update_status", "pending")]
    public void Status_IsKept_OnlyOnUpdateStatus(string action, string? expected)
    {
        var parsed = OpenAiTurnInterpreter.Parse($$"""{"action":"{{action}}","status":"pending"}""");

        Assert.Equal(expected, parsed!.Status);
    }

    [Fact]
    public void AStatusUpdate_InRomanUrdu_IsNotPenalisedForLackingTheEnglishWord()
    {
        var action = new TurnAction { Action = TurnAction.UpdateStatus, Status = "shipped", CustomerName = "Sara", Score = 9 };

        var selection = ConversationPipeline.SelectAction(action, "Sara ka order bhej diya");

        Assert.Equal(CandidateDecision.Select, selection.Decision);
    }
}

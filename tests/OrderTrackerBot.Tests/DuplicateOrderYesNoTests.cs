using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

// The "same order again?" question has two taps: it is a new order / cancel it ("1" / "2" still work). "New order" only opens the normal slip: the save still needs its own YES. A bare YES / NO never saves.
public class DuplicateOrderYesNoTests : IDisposable
{
    private const string Phone = "923001234567";
    private const string Draft = "new order: Sara Khan, Shirt 2, 03001112222, Model Town Lahore";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly List<string> _text = new();
    private readonly List<string> _buttonBodies = new();
    private readonly List<string> _rowIds = new();

    public DuplicateOrderYesNoTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _text.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _buttonBodies.Add(b)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, _, _, sections, _) =>
            {
                _rowIds.Clear();
                _rowIds.AddRange(sections.SelectMany(s => s.Rows).Select(r => r.Id));
                Assert.All(sections.SelectMany(s => s.Rows), r => Assert.True(r.Title.Length <= 24, r.Title));
                Assert.True(_rowIds.Count <= 10);
            }).Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), Draft, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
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
    }

    private async Task<(ConversationEngine Engine, AppDbContext Db)> DraftAsync(bool buttons = true)
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collections", OnboardingComplete = true, Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        db.Products.Add(new Product { SellerId = seller.Id, Name = "Shirt", Price = 1800 });
        await db.SaveChangesAsync();
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(),
            features: new FeatureOptions { ShortcutButtons = false, ConfirmButtons = buttons });
        await engine.HandleIncomingMessageAsync(Phone, Draft, default);
        return (engine, db);
    }

    private async Task<(ConversationEngine Engine, AppDbContext Db)> DuplicateAsync()
    {
        var (engine, db) = await DraftAsync();
        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        await engine.HandleIncomingMessageAsync(Phone, Draft, default); // the same order again
        Assert.Equal(ConversationState.AwaitingDuplicateOrderConfirmation, db.Sessions.Single().State);
        return (engine, db);
    }

    [Theory]
    [InlineData("✅ Naya order hai")]
    [InlineData("1")]
    [InlineData("pehla")]
    [InlineData("1️⃣")]
    public async Task DuplicateQuestion_NewOrder_ShowsTheSlip_AndSavesOnlyAfterYes(string answer)
    {
        var (engine, db) = await DuplicateAsync();
        using var _ = db;
        _text.Clear();
        _buttonBodies.Clear();
        await engine.HandleIncomingMessageAsync(Phone, answer, default);

        Assert.Equal(1, await db.Orders.CountAsync());
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, db.Sessions.Single().State);
        Assert.Contains(_buttonBodies.Concat(_text), m => m.Contains("Sara Khan") && m.Contains("3,600"));

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);
        Assert.Equal(2, await db.Orders.CountAsync());
        Assert.Equal(ConversationState.Idle, db.Sessions.Single().State);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("✅ Naya order hai")]
    public async Task DuplicateQuestion_TheAnswerSentTwice_StillSavesNothing(string answer)
    {
        var (engine, db) = await DuplicateAsync();
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, answer, default);
        await engine.HandleIncomingMessageAsync(Phone, answer, default);

        Assert.Equal(1, await db.Orders.CountAsync());
    }

    [Theory]
    [InlineData("❌ Duplicate hai")]
    [InlineData("❌ Galti, cancel")]   // the label on buttons sent before the wording was polished
    [InlineData("2")]
    [InlineData("doosra")]
    public async Task DuplicateQuestion_CancelTapCancels(string answer)
    {
        var (engine, db) = await DuplicateAsync();
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, answer, default);

        Assert.Equal(1, await db.Orders.CountAsync());
        Assert.Equal(ConversationState.Idle, db.Sessions.Single().State);
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("Yes")]
    public async Task DuplicateQuestion_ABareYes_NeverSaves_AndAsksAgain(string answer)
    {
        var (engine, db) = await DuplicateAsync();
        using var _ = db;
        _text.Clear();
        await engine.HandleIncomingMessageAsync(Phone, answer, default);

        Assert.Equal(1, await db.Orders.CountAsync());
        Assert.Equal(ConversationState.AwaitingDuplicateOrderConfirmation, db.Sessions.Single().State);
    }

    [Theory]
    [InlineData("no")]
    [InlineData("cancel")]
    [InlineData("nahi")]
    [InlineData("band karo")]
    public async Task DuplicateQuestion_ARefusal_DropsTheDuplicate_AndSavesNothing(string answer)
    {
        var (engine, db) = await DuplicateAsync();
        using var _ = db;
        await engine.HandleIncomingMessageAsync(Phone, answer, default);

        Assert.Equal(1, await db.Orders.CountAsync());
        Assert.Equal(ConversationState.Idle, db.Sessions.Single().State);
    }

    public void Dispose() => _dbFactory.Dispose();
}

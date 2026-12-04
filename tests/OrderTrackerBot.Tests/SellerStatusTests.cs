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

public class SellerStatusTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();
    private readonly List<string> _sent = new();

    public SellerStatusTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text))
            .Returns(Task.CompletedTask);
    }

    private ConversationEngine CreateEngine(AppDbContext db) => new(db, _ai.Object, _sender.Object, _founderAlerts.Object);

    private async Task OnboardAsync(AppDbContext db)
    {
        var engine = CreateEngine(db);
        foreach (var step in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "skip", "Shirt - 1800", "done" })
            await engine.HandleIncomingMessageAsync(Phone, step, default);
        _sent.Clear();
    }

    [Theory]
    [InlineData(SellerStatus.Disabled, "abhi band hai")]
    [InlineData(SellerStatus.Cancelled, "band ho chuka hai")]
    public async Task NonActiveSeller_GetsOnlyTheBlockReply(SellerStatus status, string expectedText)
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        (await db.Sellers.FirstAsync()).Status = status;
        await db.SaveChangesAsync();

        await CreateEngine(db).HandleIncomingMessageAsync(Phone, "orders today", default);

        var reply = Assert.Single(_sent);
        Assert.Contains(expectedText, reply);
    }

    [Theory]
    [InlineData(SellerStatus.Disabled)]
    [InlineData(SellerStatus.Cancelled)]
    public async Task NonActiveSeller_QueuedActionsDoNotRun(SellerStatus status)
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var seller = await db.Sellers.Include(s => s.Session).FirstAsync();
        seller.Status = status;
        var queued = new TurnAction { Action = TurnAction.AddProduct, Products = { new AiNewProduct { Name = "Cap", Price = 500 } } };
        var ctx = new SessionContextData();
        ctx.ModelQueue.Add(new QueuedModelTurn(queued, "Cap 500"));
        seller.Session!.ContextJson = ctx.ToJson();
        await db.SaveChangesAsync();

        await CreateEngine(db).HandleIncomingMessageAsync(Phone, "yes", default);

        Assert.False(await db.Products.AnyAsync(p => p.Name == "Cap"));
        Assert.Single(_sent);
        Assert.True(await db.MessageLogs.AsNoTracking().AnyAsync(m => m.Direction == "inbound" && m.RawText == "yes"));
    }

    [Theory]
    [InlineData("voice")]
    [InlineData("image")]
    [InlineData("document")]
    [InlineData("form")]
    public async Task NonActiveSeller_OtherMessageKinds_GetOnlyTheBlockReply(string kind)
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        (await db.Sellers.FirstAsync()).Status = SellerStatus.Disabled;
        await db.SaveChangesAsync();
        var products = await db.Products.CountAsync();
        var inbound = await db.MessageLogs.CountAsync(m => m.Direction == "inbound");
        var engine = CreateEngine(db);

        await (kind switch
        {
            "voice" => engine.HandleAudioMessageAsync(Phone, "m1"),
            "image" => engine.HandleImageMessageAsync(Phone, "m1", null),
            "document" => engine.HandleDocumentMessageAsync(Phone, "m1", "a.xlsx", null),
            _ => engine.HandleFlowSubmissionAsync(Phone, """{"flow_token":"product","name":"Cap","price":"500"}"""),
        });

        Assert.Contains("abhi band hai", Assert.Single(_sent));
        Assert.Equal(products, await db.Products.CountAsync());
        Assert.Equal(inbound + 1, await db.MessageLogs.CountAsync(m => m.Direction == "inbound"));
    }

    [Fact]
    public async Task ActiveSeller_IsProcessedNormally_AfterBeingReEnabled()
    {
        using var db = _dbFactory.CreateContext();
        await OnboardAsync(db);
        var seller = await db.Sellers.FirstAsync();
        seller.Status = SellerStatus.Disabled;
        await db.SaveChangesAsync();
        var engine = CreateEngine(db);
        await engine.HandleIncomingMessageAsync(Phone, "orders today", default);
        _sent.Clear();

        seller.Status = SellerStatus.Active;
        await db.SaveChangesAsync();
        await engine.HandleIncomingMessageAsync(Phone, "orders today", default);

        Assert.DoesNotContain(_sent, m => m.Contains("account"));
        Assert.NotEmpty(_sent);
    }

    public void Dispose() => _dbFactory.Dispose();
}

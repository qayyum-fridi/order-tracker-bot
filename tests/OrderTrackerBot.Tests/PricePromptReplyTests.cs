using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>The "what is its price?" prompt for one new product: its text, its Cancel button, and replies that carry details with the price.</summary>
public class PricePromptReplyTests : IDisposable
{
    private const string Phone = "923001234567";
    private const string Name = "chiffon dupatta";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly List<string> _sent = new();
    private readonly List<(string Body, IReadOnlyList<string> Labels)> _buttons = new();

    public PricePromptReplyTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text))
            .Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, labels, _) => _buttons.Add((body, labels)))
            .Returns(Task.CompletedTask);
    }

    private async Task<ConversationEngine> WaitingForPriceAsync(AppDbContext db, AiNewProduct? product = null, string said = "ek chiffon dupatta naya product hai")
    {
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, new Mock<IFounderAlertNotifier>().Object);
        foreach (var step in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "skip", "Shirt - 1800", "done" })
            await engine.HandleIncomingMessageAsync(Phone, step, default);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "add_products", NewProducts = { product ?? new AiNewProduct { Name = Name } } });
        _sent.Clear();
        _buttons.Clear();
        await engine.HandleIncomingMessageAsync(Phone, said, default);
        _ai.Invocations.Clear();
        return engine;
    }

    [Fact]
    public async Task OneProduct_ThePromptExplainsOptionalDetails_AndCarriesACancelButton()
    {
        using var db = _dbFactory.CreateContext();
        await WaitingForPriceAsync(db);

        var (body, labels) = Assert.Single(_buttons, b => b.Body.Contains("naya product: " + Name));
        Assert.Equal(new[] { "❌ Cancel" }, labels);
        Assert.Contains("Iski sale price likhein (saath cost ya stock bhi likh sakte hain):", body);
        Assert.Contains("3500, cost 2200, stock 15", body);
        Assert.Contains("🎤 Bol kar: \"paintis sau\"", body);
        Assert.Contains("✏️ Preview par bhi badal sakte hain, jaise: cost 2200", body);
        Assert.DoesNotContain("Ruk jana", body);
        Assert.True(body.Length <= 1024);
    }

    [Theory]
    [InlineData("3500", null, null, null)]
    [InlineData("3500, cost 2200, stock 15", 2200, 15, null)]
    [InlineData("3,500, cost 2,200, stock 15", 2200, 15, null)]
    [InlineData("chiffon dupatta - 3500, cost 2200, stock 15", 2200, 15, null)]
    [InlineData("chiffon dupatta - 3500, cost 2200, stock 15, category dupatta", 2200, 15, "dupatta")]
    public async Task TheReply_SavesThePriceAndTheDetailsSentWithIt_WithoutAi(string reply, int? cost, int? stock, string? category)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await WaitingForPriceAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, reply, default);

        var product = await db.Products.AsNoTracking().SingleAsync(p => p.Name == Name);
        Assert.Equal(3500m, product.Price);
        Assert.Equal((decimal?)cost, product.CostPrice);
        Assert.Equal(stock, product.StockQty);
        Assert.Equal(category, product.Category);
        _ai.Verify(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DetailsInTheReply_MergeWithWhatWasSaidBefore_AndTheNewerValueWins()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await WaitingForPriceAsync(db, new AiNewProduct { Name = Name, Cost = 2000, Stock = 15 },
            "mere paas ek chiffon dupatta naya product hai jis ki kharid 2000 aur tadaad 15 hai");

        await engine.HandleIncomingMessageAsync(Phone, "3500, cost 2200", default);

        var product = await db.Products.AsNoTracking().SingleAsync(p => p.Name == Name);
        Assert.Equal(2200m, product.CostPrice);
        Assert.Equal(15, product.StockQty);
    }

    [Fact]
    public async Task TheCancelTap_DropsTheWaitingProduct()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await WaitingForPriceAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "❌ Cancel", default);

        Assert.Contains(_sent, m => m.Contains("Product save nahi hua"));
        var ctx = SessionContextData.FromJson((await db.Sessions.AsNoTracking().FirstAsync()).ContextJson);
        Assert.Null(ctx.PendingPriceProducts);
        Assert.Null(ctx.PendingProductExtras);
    }

    public void Dispose() => _dbFactory.Dispose();
}

using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>
/// An uncaptioned photo the picture reader cannot place is read as a document and previewed. Nothing is saved before YES,
/// and on YES only new products and customers are saved.
/// </summary>
public class PhotoDocumentPreviewTests : IDisposable
{
    private const string Phone = "923001234599";

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly List<string> _buttonBodies = new();

    public PhotoDocumentPreviewTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _buttonBodies.Add(body))
            .Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        // The price-list read finds nothing, so the document path is the one that can answer.
        _ai.Setup(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading());
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
    }

    public void Dispose() => _dbFactory.Dispose();

    private async Task<ConversationEngine> OnboardAsync(AppDbContext db)
    {
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha.collections", "Lawn Suit - 3500", "done" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        _buttonBodies.Clear();
        return engine;
    }

    private void ReadDocument(AiDocumentReading? reading) =>
        _ai.Setup(a => a.ReadDocumentAsync(It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(reading);

    /// <summary>One new product and one new customer, and an order that the preview must say is not saved yet.</summary>
    private static AiDocumentReading ShopSheet(bool withOrder = false)
    {
        var reading = new AiDocumentReading { DocumentTypes = { "product_catalog" }, PageDate = "02/12/26" };
        reading.Products.Add(new AiDocumentProduct { Row = 1, Name = "Silk Stole", SellingPrice = "900", CostPrice = "600" });
        reading.Customers.Add(new AiDocumentCustomer { Row = 1, Name = "Sara", Phone = "03001234567", City = "Lahore" });
        if (withOrder)
            reading.Orders.Add(new AiDocumentOrder { Row = 2, CustomerName = "Bilal", Phone = "03111234567", Items = { new AiDocumentItem { Name = "Chadar", Total = "900" } } });
        return reading;
    }

    private static async Task<(int Customers, int Products)> CountsAsync(AppDbContext db) =>
        (await db.Customers.CountAsync(), await db.Products.CountAsync());

    [Fact]
    public async Task Document_photo_is_previewed_and_nothing_is_saved_before_yes()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        ReadDocument(ShopSheet());
        var before = await CountsAsync(db);

        await engine.HandleImageMessageAsync(Phone, "media-doc", null, default);

        var preview = Assert.Single(_buttonBodies);
        Assert.Contains("Silk Stole", preview);
        Assert.Contains("👤 Customers: 1", preview);
        Assert.Contains("📅 Date: 02/12/26", preview);
        Assert.Equal(ConversationState.AwaitingImportConfirmation, db.Sessions.Single().State);
        Assert.Equal(before, await CountsAsync(db));
    }

    [Fact]
    public async Task Yes_saves_only_the_new_product_and_customer()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        ReadDocument(ShopSheet(withOrder: true));
        await engine.HandleImageMessageAsync(Phone, "media-doc", null, default);
        var before = await CountsAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "yes", default);

        var after = await CountsAsync(db);
        Assert.Equal(before.Customers + 1, after.Customers);
        Assert.Equal(before.Products + 1, after.Products);
        Assert.Equal(ConversationState.Idle, db.Sessions.Single().State);
        Assert.Equal("Sara", await db.Customers.Where(c => c.Phone == "03001234567").Select(c => c.Name).SingleAsync());
        Assert.False(await db.Customers.AnyAsync(c => c.Phone == "03111234567"));  // the order's customer is not saved yet
    }

    [Fact]
    public async Task Preview_says_orders_are_not_saved_yet()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        ReadDocument(ShopSheet(withOrder: true));

        await engine.HandleImageMessageAsync(Phone, "media-doc", null, default);

        Assert.Contains("order(s) abhi save nahi honge", Assert.Single(_buttonBodies));
    }

    [Fact]
    public async Task No_saves_nothing_and_returns_to_idle()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        ReadDocument(ShopSheet());
        await engine.HandleImageMessageAsync(Phone, "media-doc", null, default);
        var before = await CountsAsync(db);

        await engine.HandleIncomingMessageAsync(Phone, "no", default);

        Assert.Equal(before, await CountsAsync(db));
        Assert.Equal(ConversationState.Idle, db.Sessions.Single().State);
    }

    [Fact]
    public async Task Failed_read_falls_back_to_the_three_type_buttons()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        ReadDocument(null);

        await engine.HandleImageMessageAsync(Phone, "media-doc", null, default);

        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(),
            It.Is<IReadOnlyList<string>>(b => b.SequenceEqual(ConversationEngine.PhotoIdleButtons)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Nothing_new_to_save_falls_back_to_the_type_buttons()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        var sellerId = db.Sellers.Single().Id;
        db.Products.Add(new OrderTrackerBot.Domain.Entities.Product { SellerId = sellerId, Name = "Silk Stole", Price = 900, UnitType = "piece", UnitQty = 1, IsActive = true });
        db.Customers.Add(new OrderTrackerBot.Domain.Entities.Customer { SellerId = sellerId, Name = "Sara", Phone = "03001234567" });
        await db.SaveChangesAsync();
        ReadDocument(ShopSheet());

        await engine.HandleImageMessageAsync(Phone, "media-doc", null, default);

        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(),
            It.Is<IReadOnlyList<string>>(b => b.SequenceEqual(ConversationEngine.PhotoIdleButtons)), It.IsAny<CancellationToken>()), Times.Once);
    }
}

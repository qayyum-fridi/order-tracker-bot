using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>Seller-specific product aliases: learned only from the seller's own "2 = another name for X" answer, never shared between sellers, never over a real product name.</summary>
public class ProductAliasTests : IDisposable
{
    private const string Phone = "923001234567";
    private const string OtherPhone = "923009876543";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly List<string> _sent = new();

    public ProductAliasTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text))
            .Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body))
            .Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _sent.Add(body))
            .Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order", IsOrderAttempt = true,
                Order = new AiOrderDraft { CustomerName = "Yusrah", Phone = "03457278990", Items = { new AiOrderItemDraft { ProductName = "Lawn", Quantity = 2 } } }
            });
    }

    public void Dispose() => _dbFactory.Dispose();

    private async Task<ConversationEngine> OnboardAsync(AppDbContext db, string phone)
    {
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object, media: _media.Object);
        foreach (var step in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "skip", "Shirt - 1800", "done" })
            await engine.HandleIncomingMessageAsync(phone, step, default);
        _sent.Clear();
        return engine;
    }

    [Fact]
    public async Task SellerAnswer_TwoWithAName_LearnsTheAlias_ForThatSellerOnly()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db, Phone);
        await engine.HandleIncomingMessageAsync(Phone, "Yusrah 03457278990 2 lawn order place karo", default);
        await engine.HandleIncomingMessageAsync(Phone, "2 Shirt", default);

        var alias = await db.ProductAliases.SingleAsync();
        var seller = await db.Sellers.SingleAsync();
        Assert.Equal("lawn", alias.Alias);
        Assert.Equal(seller.Id, alias.SellerId);
        Assert.Equal((await db.Products.SingleAsync(p => p.Name == "Shirt")).Id, alias.ProductId);
        Assert.Equal(1, alias.ApprovedCount);
    }

    [Fact]
    public async Task LearnedAlias_ResolvesTheNextOrder_WithoutAskingAgain()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db, Phone);
        var seller = await db.Sellers.SingleAsync();
        db.ProductAliases.Add(new ProductAlias { SellerId = seller.Id, ProductId = (await db.Products.SingleAsync(p => p.Name == "Shirt")).Id, Alias = "lawn" });
        await db.SaveChangesAsync();

        await engine.HandleIncomingMessageAsync(Phone, "Yusrah 03457278990 2 lawn order place karo", default);

        Assert.DoesNotContain(_sent, m => m.Contains("catalog mein nahi mila"));
        Assert.Contains(_sent, m => m.Contains("Confirm order"));
    }

    [Fact]
    public async Task AnAliasOfOneSeller_IsNotUsedForAnotherSeller()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db, Phone);
        var first = await db.Sellers.SingleAsync();
        db.ProductAliases.Add(new ProductAlias { SellerId = first.Id, ProductId = (await db.Products.SingleAsync(p => p.Name == "Shirt")).Id, Alias = "lawn" });
        await db.SaveChangesAsync();
        await OnboardAsync(db, OtherPhone);

        await engine.HandleIncomingMessageAsync(OtherPhone, "Yusrah 03457278990 2 lawn order place karo", default);

        Assert.Contains(_sent, m => m.Contains("catalog mein nahi mila"));
    }

    [Fact]
    public async Task PriceListPhoto_RowNamedByAnAlias_IsShownAsTheSellersProduct()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db, Phone);
        var seller = await db.Sellers.SingleAsync();
        db.ProductAliases.Add(new ProductAlias { SellerId = seller.Id, ProductId = (await db.Products.SingleAsync(p => p.Name == "Shirt")).Id, Alias = "tshirt" });
        await db.SaveChangesAsync();
        _media.Setup(m => m.DownloadAsync("pic-alias", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _ai.Setup(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading { Products = { new AiPictureProduct { Name = "TShirt", Price = 1500 }, new AiPictureProduct { Name = "Cap", Price = 300 } } });

        await engine.HandleImageMessageAsync(Phone, "pic-alias", "products");

        Assert.Contains(_sent, m => m.Contains("Shirt - 1500 (update)") && !m.Contains("TShirt") && m.Contains("Cap - 300"));
    }

    [Fact]
    public void NormalizeAlias_TrimsCollapsesSpacesAndLowerCases()
    {
        Assert.Equal("lawn suit", ConversationEngine.NormalizeAlias("  Lawn   SUIT "));
        Assert.Equal("", ConversationEngine.NormalizeAlias(null));
    }
}

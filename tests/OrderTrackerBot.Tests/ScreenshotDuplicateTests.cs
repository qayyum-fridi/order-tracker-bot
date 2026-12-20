using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Ai;
using OrderTrackerBot.Tests.Hard;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>A product screenshot of something the catalog already has is warned about, and saved only by an explicit update or "separate product" tap.</summary>
public class ScreenshotDuplicateTests
{
    private const string Update = "🔄 Update karein";
    private const string Separate = "➕ Alag product";
    private const string Cancel = "❌ Cancel";

    private static async Task<(HardShopHarness Shop, int Id)> ShopWithSuit(string? attributes = null)
    {
        var shop = new HardShopHarness();
        var suit = new Product { SellerId = shop.Seller.Id, Name = "Khaddar Suit", Price = 6990, StockQty = 4, AttributesJson = attributes };
        shop.Db.Products.Add(suit);
        await shop.Db.SaveChangesAsync();
        return (shop, suit.Id);
    }

    private static TurnAction Read(string name, string extra = "") => OpenAiTurnInterpreter.Parse(
        "{\"action\":\"add_product\",\"products\":[{\"name\":\"" + name + "\",\"price\":7490" + extra + "}]}")!;

    private static void AssertWarned(HardShopHarness shop) => shop.Sender.Verify(s => s.SendButtonsMessageAsync(HardShopHarness.Phone,
        It.Is<string>(b => b.Contains("pehle se catalog mein maujood hai: Khaddar Suit (Rs.6,990, stock 4)")),
        It.Is<IReadOnlyList<string>>(l => l.SequenceEqual(new[] { Update, Separate, Cancel })), It.IsAny<CancellationToken>()), Times.Once);

    [Theory]
    [InlineData("Khaddar Suit", "")]
    [InlineData("KHADDAR   suit", "")]
    [InlineData("Khaddar Suit", ",\"colors\":[\"Green\"]")]
    public async Task SameName_WarnsWithThreeButtons_AndSavesNothingYet(string name, string extra)
    {
        var (shop, _) = await ShopWithSuit();
        using var _shop = shop;
        var before = await shop.Fingerprint();

        await shop.Screenshot(Read(name, extra));

        AssertWarned(shop);
        Assert.Equal(before, await shop.Fingerprint());
    }

    [Fact]
    public async Task SameSiteSku_UnderAnotherName_Warns()
    {
        var (shop, _) = await ShopWithSuit("""{"site sku":"KS-991"}""");
        using var _shop = shop;

        await shop.Screenshot(Read("Winter Embroidered Collection", ",\"attributes\":[{\"key\":\"sku\",\"value\":\"ks-991\"}]"));

        AssertWarned(shop);
    }

    [Fact]
    public async Task Cancel_ChangesNothing_AndClosesTheQuestion()
    {
        var (shop, _) = await ShopWithSuit();
        using var _shop = shop;
        var before = await shop.Fingerprint();

        await shop.Screenshot(Read("Khaddar Suit"));
        await shop.Say(Cancel);

        Assert.Equal(before, await shop.Fingerprint());
        Assert.Equal(ConversationState.Idle, shop.State);
        Assert.Null(shop.Ctx.ModelEdit);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"colors\":[\"Green\"]")]
    public async Task Update_ChangesTheExistingProduct_AndCreatesNone(string extra)
    {
        var (shop, id) = await ShopWithSuit();
        using var _shop = shop;
        var count = await shop.Db.Products.CountAsync();

        await shop.Screenshot(Read("Khaddar Suit", extra));
        await shop.Say(Update);

        Assert.Equal(count, await shop.Db.Products.CountAsync());
        Assert.Equal(7490, (await shop.Db.Products.AsNoTracking().SingleAsync(p => p.Id == id)).Price);
        Assert.Equal(ConversationState.Idle, shop.State);
    }

    [Fact]
    public async Task Separate_AddsASecondProduct_AndLeavesTheFirstAlone()
    {
        var (shop, id) = await ShopWithSuit();
        using var _shop = shop;
        var count = await shop.Db.Products.CountAsync();

        await shop.Screenshot(Read("Khaddar Suit"));
        await shop.Say(Separate);

        Assert.Equal(count + 1, await shop.Db.Products.CountAsync());
        Assert.Equal(6990, (await shop.Db.Products.AsNoTracking().SingleAsync(p => p.Id == id)).Price);
        Assert.Equal(7490, (await shop.Db.Products.AsNoTracking().SingleAsync(p => p.Name == "Khaddar Suit (2)")).Price);
    }

    [Fact]
    public async Task BareYes_DoesNotSave_TheQuestionStaysOpen()
    {
        var (shop, _) = await ShopWithSuit();
        using var _shop = shop;
        var before = await shop.Fingerprint();

        await shop.Screenshot(Read("Khaddar Suit"));
        await shop.Say("Yes");

        Assert.Equal(before, await shop.Fingerprint());
        Assert.Equal(ConversationState.AwaitingModelStatusConfirmation, shop.State);
    }

    [Fact]
    public async Task OtherColourOfAColouredListing_IsAVariant_NotADuplicate()
    {
        using var shop = new HardShopHarness();
        shop.Db.Products.Add(new Product { SellerId = shop.Seller.Id, Name = "Khaddar Suit", Color = "Red", Price = 6990 });
        await shop.Db.SaveChangesAsync();

        await shop.Screenshot(Read("Khaddar Suit", ",\"colors\":[\"Green\"]"));

        Assert.DoesNotContain(shop.Sent, m => m.Contains("maujood hai"));
        Assert.Contains(shop.Sent, m => m.Contains("Khaddar Suit - 7490, color Green"));
    }

    [Fact]
    public async Task InactiveOrAnotherSellersProduct_IsNotADuplicate()
    {
        using var shop = new HardShopHarness();
        var other = new Seller { WhatsAppPhoneNumber = "923009999999" };
        shop.Db.Sellers.Add(other);
        await shop.Db.SaveChangesAsync();
        shop.Db.Products.AddRange(new Product { SellerId = other.Id, Name = "Khaddar Suit", Price = 6990 },
            new Product { SellerId = shop.Seller.Id, Name = "Khaddar Suit", Price = 6990, IsActive = false });
        await shop.Db.SaveChangesAsync();

        await shop.Screenshot(Read("Khaddar Suit"));

        Assert.DoesNotContain(shop.Sent, m => m.Contains("maujood hai"));
    }
}

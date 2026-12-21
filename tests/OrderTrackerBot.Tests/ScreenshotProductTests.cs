using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Ai;
using OrderTrackerBot.Tests.Hard;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>
/// Products read from the Sapphire screenshots (hijab, knit abaya set, unstitched suit, dashed suit name).
/// The read fields become one product line per product; the line must read back as the same product.
/// </summary>
public class ScreenshotProductTests
{
    [Fact]
    public void Hijab_LineKeepsNameAndPriceAndColourAndFabric()
    {
        var product = new AiNewProduct
        {
            Name = "Basic Hijab", Price = 1990, Colors = new List<string> { "Burgundy" },
            Attributes = new Dictionary<string, string> { ["category"] = "Hijabs", ["fabric"] = "100% Polyester", ["sku"] = "HIJABV926011" },
        };

        Assert.Equal("Basic Hijab - 1990, color Burgundy, category Hijabs, fabric: 100% Polyester, site sku: HIJABV926011", ConversationEngine.ScreenshotProductLine(product));
    }

    [Fact]
    public void KnitAbayaSet_SiteSkuIsKeptAsADetailNotABarcode()
    {
        var product = new AiNewProduct
        {
            Name = "Knit Abaya Set", Price = 9490,
            Attributes = new Dictionary<string, string> { ["sku"] = "ABBAYAV92611_999" },
        };

        var line = ConversationEngine.ScreenshotProductLine(product);

        Assert.Equal("Knit Abaya Set - 9490, site sku: ABBAYAV92611_999", line);
        Assert.Null(CommandParser.TryParse(line)!.Product!.Extras!.Sku);
    }

    [Fact]
    public void Suit_ColourAndPieceDetailsStayOnTheLine()
    {
        var product = new AiNewProduct
        {
            Name = "Unstitched 3 Piece Printed Suit", Price = 7590, Colors = new List<string> { "Mustard" },
            Attributes = new Dictionary<string, string>
            {
                ["fabric"] = "Premium Khaddar",
                ["stole"] = "Printed Tissue Silk 2.5m",
            },
        };

        Assert.Equal("Unstitched 3 Piece Printed Suit - 7590, color Mustard, fabric: Premium Khaddar, stole: Printed Tissue Silk 2.5m",
            ConversationEngine.ScreenshotProductLine(product));
    }

    [Fact]
    public void DashedName_IsKeptWhole_SoThePriceIsNotSplitOff()
    {
        var product = new AiNewProduct { Name = "3 PIECE - EMBROIDERED PREMIUM KHADDAR SUIT", Price = 6990 };

        Assert.Equal("3 PIECE EMBROIDERED PREMIUM KHADDAR SUIT - 6990", ConversationEngine.ScreenshotProductLine(product));
    }

    [Fact]
    public void ScreenshotLine_ReadsBackAsAProductWithTheSameNameAndPrice()
    {
        var product = new AiNewProduct
        {
            Name = "Basic Hijab", Price = 1990, Colors = new List<string> { "Burgundy" },
            Attributes = new Dictionary<string, string> { ["fabric"] = "100% Polyester" },
        };

        var parsed = CommandParser.TryParse(ConversationEngine.ScreenshotProductLine(product));

        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.AddProduct, parsed!.Kind);
        Assert.Equal("Basic Hijab", parsed.Product!.Name);
        Assert.Equal(1990m, parsed.Product.Price);
    }

    [Fact]
    public void CrossedOutPrice_SavesTheCurrentPriceAndKeepsTheOldAsADetail()
    {
        var product = new AiNewProduct { Name = "Beige Lawn 3PC", Price = 7194, OldPrice = 11990 };

        Assert.Equal("Beige Lawn 3PC - 7194, old price: 11990", ConversationEngine.ScreenshotProductLine(product));
    }

    [Fact]
    public void PageAttributes_AreKeptOnTheLine()
    {
        var product = new AiNewProduct
        {
            Name = "Basic Hijab", Price = 1990,
            Attributes = new Dictionary<string, string> { ["material"] = "Silk", ["size chart"] = "Length 80" },
        };

        Assert.Equal("Basic Hijab - 1990, material: Silk, size chart: Length 80", ConversationEngine.ScreenshotProductLine(product));
    }

    [Fact]
    public void Sizes_AreOneLine_WithoutTheSharedStock()
    {
        var product = new AiNewProduct { Name = "Knit Abaya Set", Price = 9490, Stock = 12, Sizes = new List<string> { "S", "M", "L" } };

        Assert.Equal("Knit Abaya Set - 9490, sizes S/M/L", ConversationEngine.ScreenshotProductLine(product));
    }

    [Fact]
    public void MultiWordColoursAndSizes_StayWholeWhenReadBack()
    {
        var product = new AiNewProduct
        {
            Name = "Basic Hijab", Price = 1990,
            Colors = new List<string> { "Burgundy", "Off White" }, Sizes = new List<string> { "S", "Free Size" },
        };

        var extras = CommandParser.TryParse(ConversationEngine.ScreenshotProductLine(product))!.Product!.Extras!;

        Assert.Equal(new[] { "Burgundy", "Off White" }, extras.ColorList);
        Assert.Equal(new[] { "S", "Free Size" }, extras.SizeList);
    }

    [Fact]
    public async Task VariantsAndSku_SurviveConfirmationAndCatalogSave()
    {
        using var shop = new HardShopHarness();
        var payload = OpenAiTurnInterpreter.Parse("""
            {"action":"add_product","products":[{"name":"Basic Hijab","price":1990,
              "sizes":["S","M","L"],"colors":["Burgundy"],
              "attributes":[{"key":"sku","value":"HDABV1026011"},{"key":"stitching","value":"Stitched"}]}]}
            """)!;

        await shop.Screenshot(payload);

        Assert.Contains(shop.Sent, m => m.Contains("Basic Hijab - 1990, color Burgundy, sizes S/M/L, site sku: HDABV1026011, stitching: Stitched"));
        Assert.False(await shop.Db.Products.AnyAsync(p => p.Name == "Basic Hijab"));

        await shop.Say("Yes");

        var saved = await shop.Db.Products.AsNoTracking().Where(p => p.Name == "Basic Hijab").OrderBy(p => p.Id).ToListAsync();
        Assert.Equal(new[] { "S", "M", "L" }, saved.Select(p => p.Size));
        Assert.All(saved, p =>
        {
            Assert.Equal(1990, p.Price);
            Assert.Equal("Burgundy", p.Color);
            Assert.Null(p.Barcode);
            Assert.Contains("HDABV1026011", p.AttributesJson);
            Assert.Contains("Stitched", p.AttributesJson);
        });
    }

    [Fact]
    public async Task MultiVariantScreenshot_PreviewNamesEntryCount_AndYesSendsOneSummary()
    {
        using var shop = new HardShopHarness();
        var payload = OpenAiTurnInterpreter.Parse("""
            {"action":"add_product","products":[{"name":"Embellished Kaftan Abaya Set","price":12990,
              "sizes":["XS","S","M","L","XL"],"colors":["Mauve"],
              "attributes":[{"key":"fabric","value":"100% Polyester"},{"key":"sku","value":"ABBAYV102614_999"}]}]}
            """)!;

        await shop.Screenshot(payload);

        Assert.Contains(shop.Sent, m => m.Contains("(5 variants: XS, S, M, L, XL)") && m.Contains("YES"));

        var before = shop.Sent.Count;
        await shop.Say("Yes");
        var afterYes = shop.Sent.Skip(before).ToList();

        Assert.Single(afterYes, m => m.Contains("catalog mein add ho gaye!"));
        Assert.DoesNotContain(afterYes, m => m.Contains("catalog mein add ho gaya!"));
        Assert.DoesNotContain(afterYes, m => m.Contains("doosre variants"));
        var summary = afterYes.Single(m => m.Contains("catalog mein add ho gaye!"));
        Assert.Contains("Embellished Kaftan Abaya Set (Mauve) ke 5 variants (XS, S, M, L, XL) catalog mein add ho gaye!", summary);
        Assert.Contains("Price: Rs.12,990", summary);
        Assert.Equal(5, await shop.Db.Products.CountAsync(p => p.Name == "Embellished Kaftan Abaya Set"));
    }

    [Fact]
    public async Task ScreenshotOfExistingProductWithSuffixDifference_WarnsInsteadOfAddingARow()
    {
        using var shop = new HardShopHarness();
        var payload = OpenAiTurnInterpreter.Parse("""{"action":"add_product","products":[{"name":"Lawn","price":5200}]}""")!;

        await shop.Screenshot(payload);

        Assert.Contains(shop.Sent, m => m.Contains("pehle se catalog mein maujood hai") && m.Contains("Lawn Suit"));
        Assert.Equal(1, await shop.Db.Products.CountAsync(p => p.Name == "Lawn Suit"));
    }

    [Theory]
    [InlineData("Khaddar Suit", "khaddar")]
    [InlineData("KHADDAR-SET", "khaddar")]
    [InlineData("Suit", "suit")]
    [InlineData("Khaddar Shawl", "khaddar shawl")]
    public void DuplicateTitleKey_IgnoresATrailingSuitOrSet(string name, string expected) =>
        Assert.Equal(expected, ConversationEngine.DuplicateTitleKey(name));

    [Theory]
    [InlineData("Small", "S")]
    [InlineData("Double XL", "XXL")]
    [InlineData("extra large", "XL")]
    [InlineData("m", "M")]
    [InlineData("Free size", "Free Size")]
    [InlineData("Foo", null)]
    public void StandardSizes_MapsCommonSpellings(string raw, string? expected) =>
        Assert.Equal(expected, StandardSizes.Normalize(raw));

    [Theory]
    [InlineData("Ready to wear category banao", false)]
    [InlineData("Basic Hijab - 1990", false)]
    [InlineData("Basic Hijab - 1990\nKnit Abaya Set - 9490\nUnstitched Suit - 7590", true)]
    public void PastedBlock_IsConfirmedLikeAScreenshot(string message, bool expected) =>
        Assert.Equal(expected, ConversationEngine.IsPastedProductBlock(message));
}

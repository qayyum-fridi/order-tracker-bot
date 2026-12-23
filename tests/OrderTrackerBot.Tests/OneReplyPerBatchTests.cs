using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Ai;
using OrderTrackerBot.Tests.Hard;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>Work on several items (variants, orders, edits) is answered with one WhatsApp message, not one per item.</summary>
public class OneReplyPerBatchTests
{
    private const string Kaftan = "Embellished Kaftan Abaya Set";
    private const string TenVariants = "\"colors\":[\"Pink\",\"Green\"],\"sizes\":[\"XS\",\"S\",\"M\",\"L\",\"XL\"]";

    private static TurnAction Read(string products) => OpenAiTurnInterpreter.Parse("{\"action\":\"add_product\",\"products\":[" + products + "]}")!;

    private static string Product(string name, string extra) => "{\"name\":\"" + name + "\",\"price\":12990," + extra + "}";

    private static async Task<List<string>> SentBy(HardShopHarness shop, string message)
    {
        shop.Sent.Clear();
        await shop.Say(message);
        return shop.Sent.ToList();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the shortcut bar must not follow as a second message
    public async Task SeparateProduct_TwoColoursFiveSizes_IsOneMessageWithAllTenVariants(bool shortcutButtons)
    {
        using var shop = new HardShopHarness { ShortcutButtons = shortcutButtons };
        shop.Db.Products.Add(new Product { SellerId = shop.Seller.Id, Name = Kaftan, Price = 11990 });
        await shop.Db.SaveChangesAsync();
        await shop.Screenshot(Read(Product(Kaftan, TenVariants + ",\"attributes\":[{\"key\":\"sku\",\"value\":\"ABBAYV102614_999\"}]")));

        var text = Assert.Single(await SentBy(shop, "➕ Alag product"));

        Assert.StartsWith($"✅ *{Kaftan} (2)* catalog mein add ho gaya!\n• Price: Rs.12,990 (site sku: ABBAYV102614_999)\n• Variants (10):\n"
            + "  - Pink: XS, S, M, L, XL\n  - Green: XS, S, M, L, XL", text);
        Assert.DoesNotContain("doosre variants", text);
        Assert.Equal(10, await shop.Db.Products.CountAsync(p => p.Name == Kaftan + " (2)"));
    }

    [Fact]
    public async Task TwoScreenshotProducts_WithANewCategory_AreOneMessage()
    {
        using var shop = new HardShopHarness();
        const string category = ",\"attributes\":[{\"key\":\"category\",\"value\":\"Abayas\"}]";
        await shop.Screenshot(Read(Product("Kaftan One", TenVariants + category) + "," + Product("Kaftan Two", "\"sizes\":[\"S\",\"M\"]" + category)));

        var text = Assert.Single(await SentBy(shop, "Yes"));

        Assert.Contains("Category \"Abayas\" bani", text);
        Assert.Contains("*Kaftan One*", text);
        Assert.Contains("• Variants (2):\n  - S, M", text);
    }

    [Fact]
    public async Task OneNewColourOfAKnownProduct_KeepsTheSingleFormat_AndNamesTheOlderVariantsInTheSameMessage()
    {
        using var shop = new HardShopHarness();
        shop.Db.Products.Add(new Product { SellerId = shop.Seller.Id, Name = Kaftan, Color = "Black", Price = 12990 });
        await shop.Db.SaveChangesAsync();
        await shop.Screenshot(Read(Product(Kaftan, "\"colors\":[\"Pink\"]")));

        var text = Assert.Single(await SentBy(shop, "Yes"));

        Assert.Equal($"✅ {Kaftan} (Pink) catalog mein add ho gaya!\n• Price: Rs.12,990\n\nℹ️ Is naam ke doosre variants: {Kaftan} (Black)", text);
    }

    [Fact]
    public async Task StatusBatch_IsOneMessage_WithTheHeadingOnce()
    {
        using var shop = new HardShopHarness();

        var text = Assert.Single(await SentBy(shop, $"mark #{shop.AyeshaOrder} shipped aur mark #{shop.BilalOrder} shipped"));

        Assert.Contains($"#{shop.AyeshaOrder} (", text);
        Assert.Contains($"#{shop.BilalOrder} (", text);
        Assert.Equal(2, text.Split("Order ka status update ho gaya").Length);
        Assert.Equal(OrderStatus.Shipped, (await shop.OrderById(shop.BilalOrder)).Status);
    }

    [Fact]
    public async Task StatusBatch_OneCodOrderDelivered_AsksForItsCashOnce_AndYesPaysThatOrder()
    {
        using var shop = new HardShopHarness();
        await SetPayment(shop, OrderPaymentMethod.Manual, shop.BilalOrder);
        await SetPayment(shop, OrderPaymentMethod.Cod, shop.AyeshaOrder);

        var text = Assert.Single(await SentBy(shop, $"mark #{shop.AyeshaOrder} delivered aur mark #{shop.BilalOrder} delivered"));
        Assert.Contains($"Order #{shop.AyeshaOrder}: kya customer se cash receive ho gaya hai?", text);

        await shop.Say("Yes");
        Assert.Equal(PaymentStatus.Paid, (await shop.OrderById(shop.AyeshaOrder)).PaymentStatus);
        Assert.Equal(PaymentStatus.Unpaid, (await shop.OrderById(shop.BilalOrder)).PaymentStatus);
    }

    [Fact]
    public async Task StatusBatch_SeveralCodOrdersDelivered_ShowsTheLineToType_AndAYesPaysNone()
    {
        using var shop = new HardShopHarness();
        await SetPayment(shop, OrderPaymentMethod.Cod, shop.AyeshaOrder, shop.BilalOrder);

        var text = Assert.Single(await SentBy(shop, $"mark #{shop.AyeshaOrder} delivered aur mark #{shop.BilalOrder} delivered"));
        Assert.Contains($"mark #{shop.AyeshaOrder} paid", text);
        Assert.Equal(ConversationState.Idle, shop.State);

        await shop.Say("Yes");
        Assert.Equal(PaymentStatus.Unpaid, (await shop.OrderById(shop.AyeshaOrder)).PaymentStatus);
        Assert.Equal(PaymentStatus.Unpaid, (await shop.OrderById(shop.BilalOrder)).PaymentStatus);
    }

    [Fact]
    public async Task SeveralOrderEdits_OnOneYes_AreOneMessage_WithTheOrderShownOnce()
    {
        using var shop = new HardShopHarness();
        await shop.Say($"order {shop.AyeshaOrder} mein lawn suit 3 kar do aur 2 gift box add karo", new TurnAction
        {
            Action = TurnAction.EditOrder,
            OrderId = shop.AyeshaOrder,
            OrderEdits = { new AiOrderEdit { Op = "set_quantity", Item = "Lawn Suit", Quantity = 3 }, new AiOrderEdit { Op = "add", Item = "Gift Box", Quantity = 2 } },
        });

        var text = Assert.Single(await SentBy(shop, "Yes"));

        Assert.Equal(2, text.Split($"✏️ Order #{shop.AyeshaOrder}").Length);
        Assert.Contains("save ho gaya", text);
        Assert.Equal(new[] { 3, 2 }, (await shop.OrderById(shop.AyeshaOrder)).Items.OrderBy(i => i.Id).Select(i => i.Quantity));
    }

    [Fact]
    public async Task UndoNote_WithTwoActions_IsOneMessage()
    {
        using var shop = new HardShopHarness();
        await shop.Say($"mark #{shop.AyeshaOrder} shipped aur mark #{shop.BilalOrder} shipped");
        var ctx = shop.Ctx;
        ctx.LastVoiceNoteStartLogId = 0;
        ctx.LastVoiceNoteEndLogId = await shop.Db.ActionLogs.MaxAsync(l => l.Id);
        shop.Seller.Session!.ContextJson = ctx.ToJson();
        await shop.Db.SaveChangesAsync();

        var text = Assert.Single(await SentBy(shop, "undo note"));

        Assert.Contains("Is voice note ke 2 kaam wapas ho gaye", text);
        Assert.Equal(OrderStatus.Pending, (await shop.OrderById(shop.AyeshaOrder)).Status);
        Assert.Equal(OrderStatus.Pending, (await shop.OrderById(shop.BilalOrder)).Status);
    }

    [Theory]
    [InlineData(Lang.English, "has been added to your catalog!\n• Price: Rs.12,990\n• Variants (10):")]
    [InlineData(Lang.UrduScript, "کیٹلاگ میں شامل ہو گیا ہے!\n• قیمت: Rs.12,990\n• Variants (10):")]
    public void VariantSummary_HasAHandWrittenTranslation(string language, string expected)
    {
        var rows = "  - Pink: XS, S, M, L, XL\n  - Green: XS, S, M, L, XL";

        Assert.True(MessageTranslations.TryTranslate(MessageTemplates.Get("product.saved.variants", Kaftan, "Rs.12,990", 10, rows), language, out var translated));

        Assert.Contains(expected, translated);
        Assert.EndsWith(rows, translated);
    }

    private static async Task SetPayment(HardShopHarness shop, OrderPaymentMethod method, params int[] ids)
    {
        foreach (var order in await shop.Db.Orders.Where(o => ids.Contains(o.Id)).ToListAsync()) order.PaymentMethod = method;
        await shop.Db.SaveChangesAsync();
    }
}

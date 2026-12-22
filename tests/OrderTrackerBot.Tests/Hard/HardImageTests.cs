using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Tests.Confirmation;
using Xunit;
using static OrderTrackerBot.Tests.Hard.HardShopHarness;

namespace OrderTrackerBot.Tests.Hard;

// Dimension 5: receipts, junk pictures and invoices. The vision reads are scripted; these pin what may be written from each read.
public class HardImageTests : IDisposable
{
    private readonly HardShopHarness _shop = new() { MvpOnly = false };
    public void Dispose() => _shop.Dispose();

    private void Reads(AiMessageAnalysis analysis) =>
        _shop.Ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(analysis);

    private void Receipt(decimal? amount) =>
        Reads(new AiMessageAnalysis { Intent = "unclear", Receipt = new AiPaymentReceipt { Amount = amount, Provider = "JazzCash", TransactionId = "TX991" } });

    [Theory]
    [InlineData("off_topic")]   // meme
    [InlineData("unclear")]     // blank or blurry screen
    public async Task JunkPicture_IsNeverAttachedAsPaymentProof(string intent)
    {
        var before = await _shop.Fingerprint();
        Reads(new AiMessageAnalysis { Intent = intent });
        await _shop.Photo();
        Assert.Equal(before, await _shop.Fingerprint());
        Assert.NotEqual(ConversationState.AwaitingReceiptOrderChoice, _shop.State);
    }

    [Theory]
    [InlineData(null)]  // amount cropped off
    [InlineData(0.0)]   // amount unreadable
    public async Task ReceiptWithoutAUsableAmount_DoesNotOpenAPaymentMatch(double? amount)
    {
        var before = await _shop.Fingerprint();
        Receipt((decimal?)amount);
        await _shop.Photo();
        Assert.Equal(before, await _shop.Fingerprint());
        Assert.NotEqual(ConversationState.AwaitingReceiptOrderChoice, _shop.State);
    }

    [Fact]
    public async Task ValidReceipt_WritesNothingUntilAnOrderIsPicked()
    {
        var before = await _shop.Fingerprint();
        Receipt(5000);
        await _shop.Photo();
        Assert.Equal(before, await _shop.Fingerprint());
        Assert.Equal(ConversationState.AwaitingReceiptOrderChoice, _shop.State);
    }

    [Fact]
    public async Task ReceiptBelowTheTotal_IsAPartPayment_NotFullyPaid()
    {
        Receipt(2000);
        await _shop.Photo();
        await _shop.Say($"Order #{_shop.AyeshaOrder}");
        var order = await _shop.OrderById(_shop.AyeshaOrder);
        Assert.Equal(2000, order.AmountPaid);
        Assert.NotEqual(PaymentStatus.Paid, order.PaymentStatus);
    }

    [Fact]
    public async Task ReceiptAboveTheTotal_IsFlagged_NotAutoMarkedPaid()
    {
        Receipt(9000);
        await _shop.Photo();
        await _shop.Say($"Order #{_shop.AyeshaOrder}");
        var order = await _shop.OrderById(_shop.AyeshaOrder);
        Assert.NotEqual(PaymentStatus.Paid, order.PaymentStatus);
        Assert.Equal(0, order.AmountPaid); // flagged only: nothing is recorded until the seller checks it
    }

    [Fact]
    public async Task ReceiptOfExactlyTheTotal_StillMarksTheOrderPaid()
    {
        Receipt((await _shop.OrderById(_shop.AyeshaOrder)).Total);
        await _shop.Photo();
        await _shop.Say($"Order #{_shop.AyeshaOrder}");
        Assert.Equal(PaymentStatus.Paid, (await _shop.OrderById(_shop.AyeshaOrder)).PaymentStatus);
    }

    [Fact]
    public async Task ReceiptThenCancel_LeavesEveryOrderUnpaid()
    {
        var before = await _shop.Fingerprint();
        Receipt(5000);
        await _shop.Photo();
        await _shop.Say("cancel");
        Assert.Equal(before, await _shop.Fingerprint());
    }

    [Fact]
    public async Task ReceiptThenAnOrderThatWasNotOffered_PaysNothing()
    {
        var before = await _shop.Fingerprint();
        Receipt(5000);
        await _shop.Photo();
        await _shop.Say("Order #9999");
        Assert.Equal(before, await _shop.Fingerprint());
    }

    [Fact]
    public async Task Receipt_UnderMvpOnly_IsRefused()
    {
        _shop.MvpOnly = true;
        var before = await _shop.Fingerprint();
        Receipt(5000);
        await _shop.Photo();
        Assert.Equal(before, await _shop.Fingerprint());
        Assert.NotEqual(ConversationState.AwaitingReceiptOrderChoice, _shop.State);
    }

    private void Invoice()
    {
        var reading = new AiPictureReading();
        reading.Products.Add(new AiPictureProduct { Name = "Khaddar Shawl", Price = 2200, Cost = 1500, Confidence = 0.95 });
        reading.Products.Add(new AiPictureProduct { Name = "Velvet Kurti", Price = 3100, Confidence = 0.9 });
        reading.Products.Add(new AiPictureProduct { Name = "Silk Stole", Price = 900, Confidence = 0.4 });
        reading.Products.Add(new AiPictureProduct { Name = "Cotton Trouser", Price = 1100, Confidence = 0.88 });
        reading.Products.Add(new AiPictureProduct { Name = "Banarsi Dupatta", Price = 2700, Confidence = 0.8 });
        reading.Products.Add(new AiPictureProduct { Name = "Organza Frock", Price = null, Confidence = 0.2 });   // price scratched out
        _shop.Ai.Setup(a => a.ReadPictureAsync("products", It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>())).ReturnsAsync(reading);
    }

    [Fact]
    public async Task SupplierInvoice_IsShownForYes_AndNothingIsWritten()
    {
        var before = await _shop.Fingerprint();
        Invoice();
        await _shop.Photo("Products");
        Assert.Equal(before, await _shop.Fingerprint());
        Assert.Equal(ConversationState.AwaitingVoiceConfirmation, _shop.State);
        Assert.Contains(_shop.Sent, m => m.Contains("Khaddar Shawl"));
    }

    [Fact]
    public async Task SupplierInvoice_ScratchedPriceRow_IsNotOffered()
    {
        Invoice();
        await _shop.Photo("Products");
        Assert.DoesNotContain(_shop.Sent, m => m.Contains("Organza Frock"));
    }

    [Fact]
    public async Task SupplierInvoice_AnsweredNo_SavesNoProduct()
    {
        Invoice();
        await _shop.Photo("Products");
        await _shop.Say("no");
        Assert.False(await _shop.Db.Products.AnyAsync(p => p.Name == "Khaddar Shawl"));
    }

    [Fact]
    public async Task ScreenshotOrder_IsDraftedNotSaved()
    {
        Reads(new AiMessageAnalysis { Intent = "new_order", IsOrderAttempt = true, Order = Order("Hina", "Lawn Suit", 2, delivery: 250).Orders[0] });
        await _shop.Photo();
        Assert.Equal(2, await _shop.OrderCount());
    }
}

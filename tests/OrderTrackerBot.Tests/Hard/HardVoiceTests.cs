using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using Xunit;
using static OrderTrackerBot.Tests.Hard.HardShopHarness;

namespace OrderTrackerBot.Tests.Hard;

// Dimension 4: noisy speech-to-text. Number reading is deterministic; the rest pins that a voice note cannot write without YES or with an unsaid figure.
public class HardVoiceTests : IDisposable
{
    private readonly HardShopHarness _shop = new();
    public void Dispose() => _shop.Dispose();

    [Theory]
    [InlineData("saade teen hazar", 3500)]
    [InlineData("paune do hazar", 1750)]
    [InlineData("dedh lakh", 150000)]
    [InlineData("sawa do hazar", 2250)]
    [InlineData("dhai hazaar", 2500)]
    [InlineData("uhh matlab sarhay chay sau rupay", 650)]
    public void SpokenAmounts(string transcript, long expected) => Assert.Contains(expected, SpokenNumbers.Amounts(transcript));

    [Theory]
    [InlineData("zero teen sau ek do teen char paanch che saat", "03001234567")]
    [InlineData("number hai zero teen do ek paanch paanch paanch saat saat aath aath", "03215557788")]
    [InlineData("zero teen double zero ek do teen char paanch che saat", "03001234567")]
    public void DictatedPhones(string transcript, string expected) => Assert.Equal(expected, SpokenNumbers.DictatedPhone(transcript));

    [Theory]
    [InlineData("Sana ko do loan suit bhejne hain")]
    [InlineData("Sana ko do lon suit bhejne hain")]
    [InlineData("Sana ko do shifon dupatta bhejne hain")]
    public async Task PhoneticallyCorruptedOrder_IsNeverSavedWithoutYes(string transcript)
    {
        await _shop.Hear(transcript, Order("Sana", transcript.Contains("shifon") ? "Chiffon Dupatta" : "Lawn Suit", 2));
        Assert.Equal(2, await _shop.OrderCount());
    }

    [Theory]
    [InlineData("Ayesha ka parcel deliver kar diya")]
    [InlineData("Ayesha ka order delivred")]
    public async Task SpokenDelivery_WaitsForYes(string transcript)
    {
        var before = await _shop.Fingerprint();
        await _shop.Hear(transcript, new TurnAction { Action = TurnAction.UpdateStatus, CustomerName = "Ayesha", Status = "delivered" });
        Assert.Equal(before, await _shop.Fingerprint());
    }

    [Theory]
    [InlineData("Bilal ne saade teen hazar payd kar diye")]
    [InlineData("Bilal ke saade teen hazar jama ho gaye")]
    public async Task SpokenPayment_WaitsForYes(string transcript)
    {
        var before = await _shop.Fingerprint();
        await _shop.Hear(transcript, new TurnAction { Action = TurnAction.RecordPayment, CustomerName = "Bilal", Amount = 3500 });
        Assert.Equal(before, await _shop.Fingerprint());
    }

    [Fact]
    public async Task AmountTenTimesWhatWasSaid_IsNotRecordedEvenAfterYes()
    {
        await _shop.Hear("Bilal ne saade teen hazar diye", new TurnAction { Action = TurnAction.RecordPayment, CustomerName = "Bilal", Amount = 35000 });
        await _shop.Say("yes");
        Assert.Equal(0, (await _shop.OrderById(_shop.BilalOrder)).AmountPaid);
    }

    private const string Rambling = "Assalam o alaikum bhai kya haal hai... acha suno wo jo kal wali madam thin na Ayesha Lahore wali unka parcel nikal gaya hai TCS se tracking number 78654321 hai aur haan unke 500 advance aa gaye hain baqi COD hai";

    private static TurnAction RamblingAction(string tracking) => new()
    {
        Action = TurnAction.SetTracking, CustomerName = "Ayesha", Courier = "TCS", Value = tracking,
        Also = { new TurnAction { Action = TurnAction.RecordPayment, CustomerName = "Ayesha", Amount = 500 } },
    };

    [Fact]
    public async Task RamblingNote_WritesNeitherTrackingNorAdvanceBeforeYes()
    {
        var before = await _shop.Fingerprint();
        await _shop.Hear(Rambling, RamblingAction("78654321"));
        Assert.Equal(before, await _shop.Fingerprint());
    }

    [Fact]
    public async Task RamblingNote_InventedTrackingNumber_IsNeverSaved()
    {
        await _shop.Hear(Rambling, RamblingAction("78654329"));
        await _shop.Say("yes");
        Assert.NotEqual("78654329", (await _shop.OrderById(_shop.AyeshaOrder)).TrackingNumber);
    }
}

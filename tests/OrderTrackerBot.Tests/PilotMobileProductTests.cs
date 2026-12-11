using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Tests.Confirmation;
using Xunit;

namespace OrderTrackerBot.Tests;

// Mobile & accessories pilot: "20W" and "20 watt" name the same charger, so typing it twice never creates a second product.
public class PilotMobileProductTests : IDisposable
{
    private const string Phone = "923001234597";

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();

    public PilotMobileProductTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
    }

    public void Dispose() => _dbFactory.Dispose();

    [Fact]
    public async Task Watt_spellings_of_one_charger_do_not_create_a_duplicate_product()
    {
        using var db = _dbFactory.CreateContext();
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object);
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ali Mobiles", "Lahore, Mobile accessories, @ali.mobiles", "Fast Charger 20W - 1800, stock 40", "done" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);

        await engine.HandleIncomingMessageAsync(Phone, "Fast Charger 20 watt - 1800, stock 10", default);

        var names = await db.Products.AsNoTracking()
            .Where(p => p.Seller!.WhatsAppPhoneNumber == Phone)
            .Select(p => p.Name)
            .ToListAsync();
        Assert.Single(names);
    }
}

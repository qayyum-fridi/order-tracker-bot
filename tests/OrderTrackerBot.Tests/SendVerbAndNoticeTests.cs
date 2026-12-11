using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

// "bhejein" is a send verb, not a shipment; a summary asked in the same message wins. A lookup notice belongs to its own turn only.
public class SendVerbAndNoticeTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();

    public void Dispose() => _dbFactory.Dispose();

    private async Task<int> SeedSellerWithPendingOrderAsync(string customerName)
    {
        using var db = _dbFactory.CreateContext();
        var seller = new Seller
        {
            WhatsAppPhoneNumber = Phone, BusinessName = "Ali Store", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle, ContextJson = new SessionContextData().ToJson() }
        };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        var customer = new Customer { SellerId = seller.Id, Name = customerName, Phone = "03001234567" };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        var order = new Order { SellerId = seller.Id, CustomerId = customer.Id, Status = OrderStatus.Pending, Total = 1000, CreatedAt = DateTime.UtcNow };
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order.Id;
    }

    private ConversationEngine Engine(Mock<ITurnInterpreter> turn, AppDbContext db)
    {
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        return new ConversationEngine(db, Mock.Of<IAiOrderAssistant>(), sender.Object, Mock.Of<IFounderAlertNotifier>(),
            features: new FeatureOptions { ModelFirst = "on", ShortcutButtons = false }, turn: turn.Object);
    }

    private static Mock<ITurnInterpreter> ShipmentTurn()
    {
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TurnAction { Action = TurnAction.UpdateStatus, Status = "Shipped" });
        return turn;
    }

    [Fact]
    public async Task SendVerbWithSummaryAsk_IsNotAShipment_SummaryIsShown()
    {
        var orderId = await SeedSellerWithPendingOrderAsync("Hina");
        using var db = _dbFactory.CreateContext();

        await Engine(ShipmentTurn(), db).HandleIncomingMessageAsync(Phone, "رات 11:58 (PKT) پر آرڈر بھیجیں، today's summary", default);

        Assert.Equal(OrderStatus.Pending, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).Status);
        Assert.DoesNotContain(_sent, m => m.Contains("Kis order ko"));
    }

    [Fact]
    public async Task SendVerbAlone_WithoutAnOrderReference_NeverAsksToShip()
    {
        var orderId = await SeedSellerWithPendingOrderAsync("Hina");
        using var db = _dbFactory.CreateContext();

        await Engine(ShipmentTurn(), db).HandleIncomingMessageAsync(Phone, "bhejein", default);

        Assert.Equal(OrderStatus.Pending, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).Status);
        Assert.DoesNotContain(_sent, m => m.Contains("Kis order ko"));
    }

    [Fact]
    public async Task LookupNotice_IsSentOnItsOwnTurn_NotStoredInTheQuestion()
    {
        await SeedSellerWithPendingOrderAsync("Ali");
        using var db = _dbFactory.CreateContext();
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TurnAction { Action = TurnAction.ShowOrder, CustomerName = "Hina" });

        await Engine(turn, db).HandleIncomingMessageAsync(Phone, "Hina ka order dikhao", default);

        // The notice is one message of its own: it is not folded into the question that a later reply completes.
        Assert.Single(_sent.Where(m => m.Contains("Hina") && m.Contains("nahi mila")));
        Assert.DoesNotContain(_sent, m => m.Contains("nahi mila") && m.Contains("\n") && m.Contains("order"));
    }
}

using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// A counter return is not a sale: every sales / net total the seller reads in chat is sales minus the refunds.
public class CounterReturnReportTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();

    public void Dispose() => _dbFactory.Dispose();

    private async Task<(ConversationEngine Engine, int SellerId)> ShopAsync()
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", BusinessType = "Clothing", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        var customer = new Customer { Seller = seller, Name = "Sara Khan", Phone = "03004445566" };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        var order = new Order { SellerId = seller.Id, CustomerId = customer.Id, CreatedAt = DateTime.UtcNow, Subtotal = 1800, Total = 1800, Status = OrderStatus.Delivered };
        order.Items.Add(new OrderItem { ProductNameSnapshot = "Shirt", UnitPrice = 1800, Quantity = 1 });
        db.Orders.Add(order);
        db.CounterReturns.Add(new CounterReturn { SellerId = seller.Id, ProductName = "Shirt", Quantity = 1, Amount = 500, RefundMethod = "none", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        var ai = new Mock<IAiOrderAssistant>();
        ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        return (new ConversationEngine(db, ai.Object, sender.Object, Mock.Of<IFounderAlertNotifier>()), seller.Id);
    }

    [Fact]
    public async Task Todays_summary_shows_sales_minus_the_counter_return()
    {
        var (engine, _) = await ShopAsync();

        await engine.HandleIncomingMessageAsync(Phone, "aaj ka hisaab", default);

        Assert.Contains(_sent, m => m.Contains("Rs.1,300") && !m.Contains("Kul sale (aaj): Rs.1,800"));
    }

    [Fact]
    public async Task Dashboard_report_message_subtracts_counter_returns_and_says_so()
    {
        var (engine, sellerId) = await ShopAsync();
        var yesterday = DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
        var tomorrow = DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd");

        var result = await engine.SendFromDashboardAsync(sellerId, new DashboardSendRequest("report", null, null, yesterday, tomorrow, null, null), default);

        Assert.True(result.Sent);
        var report = Assert.Single(_sent, m => m.Contains("Orders: 1"));
        Assert.Contains("Rs.1,300", report);
        Assert.Contains("Average order: Rs.1,800", report);   // the average is of real orders
        Assert.Contains("Counter returns: 1", report);
    }
}

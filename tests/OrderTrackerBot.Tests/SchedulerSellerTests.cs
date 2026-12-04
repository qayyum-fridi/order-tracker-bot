using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// The scheduler runs on its own DbContext, as in production: nothing about a seller is already tracked.
public class SchedulerSellerTests : IDisposable
{
    private static readonly DateTime FirstOfMonth = new(2026, 12, 1, 6, 0, 0, DateTimeKind.Utc);
    private readonly TestDbContextFactory _dbFactory = new();

    public void Dispose() => _dbFactory.Dispose();

    private async Task RunAsync(SellerStatus status)
    {
        var ctx = new SessionContextData { RecurringExpenses = new() { new() { Note = "kiraya", Amount = 15000 } } };
        using (var db = _dbFactory.CreateContext())
        {
            db.Sellers.Add(new Seller
            {
                WhatsAppPhoneNumber = "923001234567", BusinessName = "Ali Store", OnboardingComplete = true, Status = status,
                CreatedAt = FirstOfMonth.AddDays(-60), LastWeeklySummaryAt = FirstOfMonth,
                Session = new ConversationSession { ContextJson = ctx.ToJson() }
            });
            await db.SaveChangesAsync();
        }
        using var run = _dbFactory.CreateContext();
        await new ConversationEngine(run, Mock.Of<IAiOrderAssistant>(), Mock.Of<IWhatsAppSender>(), Mock.Of<IFounderAlertNotifier>())
            .RunScheduledJobsAsync(FirstOfMonth);
    }

    [Fact]
    public async Task OutsideTheWindow_TheNoticeIsKeptForTheNextMessage()
    {
        await RunAsync(SellerStatus.Active);

        using var db = _dbFactory.CreateContext();
        var ctx = SessionContextData.FromJson((await db.Sessions.SingleAsync()).ContextJson);
        Assert.Contains("kiraya", Assert.Single(ctx.PendingNotices!));
        Assert.NotNull(ctx.RecurringExpenses);
    }

    [Theory]
    [InlineData(SellerStatus.Disabled)]
    [InlineData(SellerStatus.Cancelled)]
    public async Task AnInactiveSeller_GetsNoScheduledWork(SellerStatus status)
    {
        await RunAsync(status);

        using var db = _dbFactory.CreateContext();
        Assert.Empty(await db.Expenses.ToListAsync());
    }
}

using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// When the weekly summary may go out: Sunday 19:00-24:00 PKT, once per Pakistan week, only to a shop with orders that is not mid-chat.
public class WeeklySummaryScheduleTests : IDisposable
{
    private const string Phone = "923001234567";

    /// <summary>A coming Sunday, 20:00 PKT. In the future, so messages logged "now" are never within the last 15 minutes of it.</summary>
    internal static DateTime SundayEveningUtc()
    {
        var day = DateTime.UtcNow.Date.AddDays(2);
        while (day.DayOfWeek != DayOfWeek.Sunday) day = day.AddDays(1);
        return DateTime.SpecifyKind(day.AddHours(15), DateTimeKind.Utc);
    }

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly DateTime _sunday = SundayEveningUtc();

    public WeeklySummaryScheduleTests() =>
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t));

    public void Dispose() => _dbFactory.Dispose();

    private int Summaries => _sent.Count(t => t.Contains("Weekly Summary"));
    private int Reminders => _sent.Count(t => t.Contains("Hafte ka record"));

    private async Task SeedAsync(bool withOrder = true)
    {
        using var db = _dbFactory.CreateContext();
        var seller = new Seller
        {
            WhatsAppPhoneNumber = Phone, BusinessName = "Ali Store", OnboardingComplete = true,
            CreatedAt = _sunday.AddDays(-60), Session = new ConversationSession()
        };
        db.Sellers.Add(seller);
        db.MessageLogs.Add(new MessageLog { Phone = Phone, Direction = "inbound", RawText = "hi" });
        await db.SaveChangesAsync();
        if (withOrder) await AddOrderAsync(_sunday.AddDays(-2));
    }

    private async Task AddOrderAsync(DateTime createdAt)
    {
        using var db = _dbFactory.CreateContext();
        var sellerId = (await db.Sellers.SingleAsync()).Id;
        var customer = new Customer { SellerId = sellerId, Name = "Sara" };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        db.Orders.Add(new Order { SellerId = sellerId, CustomerId = customer.Id, CreatedAt = createdAt });
        await db.SaveChangesAsync();
    }

    // A new context and a new engine per tick: nothing survives in memory, exactly as after a service restart.
    private async Task TickAsync(DateTime utcNow)
    {
        using var db = _dbFactory.CreateContext();
        await new ConversationEngine(db, Mock.Of<IAiOrderAssistant>(), _sender.Object, Mock.Of<IFounderAlertNotifier>())
            .RunScheduledJobsAsync(utcNow);
    }

    private async Task ResetAndSetUpAgainAsync()
    {
        using var db = _dbFactory.CreateContext();
        var seller = await db.Sellers.SingleAsync();
        await SellerAccountReset.ResetAsync(db, seller, default);
        seller.BusinessName = "Ali Store";
        seller.OnboardingComplete = true;
        db.MessageLogs.Add(new MessageLog { Phone = Phone, Direction = "inbound", RawText = "hi" });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task FiveTicksAcrossRestarts_SendOnce_ThenOnceMoreTheNextWeek()
    {
        await SeedAsync();

        for (var i = 0; i < 5; i++) await TickAsync(_sunday.AddMinutes(15 * i));

        Assert.Equal(1, Summaries);
        Assert.Equal(1, Reminders);

        await AddOrderAsync(_sunday.AddDays(5));
        await TickAsync(_sunday.AddDays(7));

        Assert.Equal(2, Summaries);
    }

    [Theory]
    [InlineData(-75)]       // Sunday 18:45 PKT
    [InlineData(4 * 60)]    // Monday 00:00 PKT
    [InlineData(14 * 60)]   // Monday 10:00 PKT
    [InlineData(72 * 60)]   // Wednesday 20:00 PKT
    public async Task OutsideSundayEvening_SendsNothing(int minutesFromSundayEvening)
    {
        await SeedAsync();
        await AddOrderAsync(_sunday.AddMinutes(minutesFromSundayEvening - 60));

        await TickAsync(_sunday.AddMinutes(minutesFromSundayEvening));

        Assert.Equal(0, Summaries);
        Assert.Equal(0, Reminders);
    }

    [Fact]
    public async Task NoOrdersInThePastSevenDays_SendsNothing()
    {
        await SeedAsync(withOrder: false);
        await AddOrderAsync(_sunday.AddDays(-9));

        for (var i = 0; i < 5; i++) await TickAsync(_sunday.AddMinutes(15 * i));

        Assert.Equal(0, Summaries);
        Assert.Equal(0, Reminders);
    }

    [Fact]
    public async Task WhileTheSellerIsChatting_Waits_ThenSendsOnce()
    {
        await SeedAsync();
        using (var db = _dbFactory.CreateContext())
        {
            db.MessageLogs.Add(new MessageLog { Phone = Phone, Direction = "inbound", RawText = "order", CreatedAt = _sunday.AddMinutes(-5) });
            await db.SaveChangesAsync();
        }

        await TickAsync(_sunday);
        Assert.Equal(0, Summaries);

        await TickAsync(_sunday.AddMinutes(15));
        await TickAsync(_sunday.AddMinutes(30));
        Assert.Equal(1, Summaries);
    }

    [Fact]
    public async Task AResetShop_GetsNoSummary_HoweverOftenItResets()
    {
        await SeedAsync();

        for (var i = 0; i < 5; i++)
        {
            await ResetAndSetUpAgainAsync();
            // Orders logged after the reset, so it is the week marker that blocks the send and not the zero-orders rule.
            await AddOrderAsync(DateTime.UtcNow);
            using var db = _dbFactory.CreateContext();
            var marker = (await db.Sellers.SingleAsync()).LastWeeklySummaryAt;
            Assert.NotNull(marker);
            Assert.InRange(marker.Value, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow);
        }

        // The Sunday that closes the week of the reset.
        var local = DateTime.UtcNow.AddHours(5);
        var sameWeekSunday = local.Date.AddDays((7 - (int)local.DayOfWeek) % 7).AddHours(20 - 5);
        await TickAsync(sameWeekSunday);

        Assert.Equal(0, Summaries);
        Assert.Equal(0, Reminders);
    }

    [Fact]
    public async Task ANewShop_StartsMarkedAsDoneForThisWeek()
    {
        using var db = _dbFactory.CreateContext();
        await new ConversationEngine(db, Mock.Of<IAiOrderAssistant>(), _sender.Object, Mock.Of<IFounderAlertNotifier>())
            .HandleIncomingMessageAsync(Phone, "start", default);

        using var check = _dbFactory.CreateContext();
        var marker = (await check.Sellers.SingleAsync()).LastWeeklySummaryAt;
        Assert.NotNull(marker);
        Assert.InRange(marker.Value, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow);
    }

    [Fact]
    public async Task AReset_DoesNotReArmTheTrialReminder()
    {
        await SeedAsync();
        var sentAt = DateTime.UtcNow.AddHours(-3);
        using (var db = _dbFactory.CreateContext())
        {
            (await db.Sellers.SingleAsync()).TrialReminderSentAt = sentAt;
            await db.SaveChangesAsync();
        }

        await ResetAndSetUpAgainAsync();

        using var check = _dbFactory.CreateContext();
        Assert.Equal(sentAt, (await check.Sellers.SingleAsync()).TrialReminderSentAt);
    }
}

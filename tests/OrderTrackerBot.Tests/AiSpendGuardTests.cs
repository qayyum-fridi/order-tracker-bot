using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

public sealed class AiSpendGuardTests : IDisposable
{
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IIssueReporter> _issues = new();
    private readonly OpenAiOptions _options = new() { ShopUsdPerHour = 1.00m, ShopUsdPerDay = 2.00m, UnpricedCallUsd = 0.25m };
    private DateTime _now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose() => _dbFactory.Dispose();

    // A new guard = a restarted app on the same database.
    private AiSpendGuard NewGuard()
    {
        var services = new ServiceCollection();
        services.AddScoped<IAppDbContext>(_ => _dbFactory.CreateContext());
        services.AddSingleton(_issues.Object);
        return new AiSpendGuard(Options.Create(_options), services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>())
        {
            UtcNow = () => _now,
        };
    }

    private void Reported(IssueCode code, Times times) =>
        _issues.Verify(i => i.ReportAsync(code, null, It.IsAny<string?>(), null, It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task The_hour_cap_stops_calls_until_the_spend_ages_out()
    {
        var guard = NewGuard();
        await guard.RecordAsync(1.00m);
        Assert.False(await guard.AllowAsync());

        _now = _now.AddMinutes(61);
        Assert.True(await guard.AllowAsync());
    }

    [Fact]
    public async Task The_day_cap_holds_after_the_hour_has_passed()
    {
        var guard = NewGuard();
        await guard.RecordAsync(0.90m);
        _now = _now.AddHours(2);
        await guard.RecordAsync(0.90m);
        _now = _now.AddHours(2);
        await guard.RecordAsync(0.20m);

        Assert.False(await guard.AllowAsync());
        _now = _now.AddHours(21);
        Assert.True(await guard.AllowAsync());
    }

    [Fact]
    public async Task Spend_logged_before_a_restart_still_counts_and_unpriced_successes_are_charged()
    {
        using (var db = _dbFactory.CreateContext())
        {
            db.AiCallLogs.Add(new AiCallLog { CreatedAt = _now.AddMinutes(-10), StatusCode = 200, EstimatedUsd = 0.75m });
            db.AiCallLogs.Add(new AiCallLog { CreatedAt = _now.AddMinutes(-5), StatusCode = 200, EstimatedUsd = null });
            db.AiCallLogs.Add(new AiCallLog { CreatedAt = _now.AddMinutes(-5), StatusCode = 500, EstimatedUsd = null });
            await db.SaveChangesAsync();
        }

        Assert.False(await NewGuard().AllowAsync());
    }

    [Fact]
    public async Task The_founder_is_told_once_near_the_cap_and_once_at_it()
    {
        var guard = NewGuard();
        await guard.RecordAsync(0.85m);
        await guard.RecordAsync(0.01m);
        Reported(IssueCodes.AiSpendNearCap, Times.Once());
        Reported(IssueCodes.AiSpendCapReached, Times.Never());

        await guard.RecordAsync(0.20m);
        await guard.AllowAsync();
        await guard.AllowAsync();
        Reported(IssueCodes.AiSpendCapReached, Times.Once());
    }

    [Fact]
    public async Task Zero_means_no_cap()
    {
        _options.ShopUsdPerHour = 0;
        _options.ShopUsdPerDay = 0;
        var guard = NewGuard();
        await guard.RecordAsync(1000m);

        Assert.True(await guard.AllowAsync());
    }

    [Fact]
    public async Task At_the_cap_the_handler_sends_nothing()
    {
        var inner = new CountingHandler();
        var guard = NewGuard();
        using var http = new HttpClient(new AiUsageHandler(Options.Create(_options), guard) { InnerHandler = inner });

        for (var i = 0; i < 4; i++) await http.PostAsync("https://api.example/v1/audio/speech", new StringContent("{}"));
        var refused = await http.PostAsync("https://api.example/v1/audio/speech", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(4, inner.Calls);
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}

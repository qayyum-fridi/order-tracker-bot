using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Infrastructure.WhatsApp;
using Xunit;

namespace OrderTrackerBot.Tests;

public class WebhookMessageGateTests : IDisposable
{
    private readonly TestDbContextFactory _dbFactory = new();

    public void Dispose() => _dbFactory.Dispose();

    // A fresh service provider = a fresh app process sharing the same database.
    private WebhookMessageGate NewGate(Action? onNewContext = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<IAppDbContext>(_ => { onNewContext?.Invoke(); return _dbFactory.CreateContext(); });
        return new WebhookMessageGate(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
    }

    [Fact]
    public async Task SameMessageId_RunsOnce_EvenAfterARestart()
    {
        var runs = 0;
        Task Handle() { runs++; return Task.CompletedTask; }

        Assert.True(await NewGate().RunOnceAsync("923001", "wamid.A", Handle, default));
        Assert.False(await NewGate().RunOnceAsync("923001", "wamid.A", Handle, default));
        Assert.True(await NewGate().RunOnceAsync("923001", "wamid.B", Handle, default));

        Assert.Equal(2, runs);
        using var db = _dbFactory.CreateContext();
        Assert.Equal(2, await db.ProcessedWebhookMessages.CountAsync());
    }

    [Fact]
    public async Task MissingMessageId_AlwaysRuns()
    {
        var runs = 0;
        var gate = NewGate();
        await gate.RunOnceAsync("923002", null, () => { runs++; return Task.CompletedTask; }, default);
        await gate.RunOnceAsync("923002", null, () => { runs++; return Task.CompletedTask; }, default);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task FailedMessage_StaysClaimed_SoARedeliveryIsNotProcessedTwice()
    {
        var gate = NewGate();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gate.RunOnceAsync("923003", "wamid.C", () => throw new InvalidOperationException("boom"), default));

        var ranAgain = false;
        Assert.False(await gate.RunOnceAsync("923003", "wamid.C", () => { ranAgain = true; return Task.CompletedTask; }, default));
        Assert.False(ranAgain);
    }

    private void Sql(string sql)
    {
        using var db = _dbFactory.CreateContext();
        db.Database.ExecuteSqlRaw(sql);
    }

    private const string FailClaims =
        "CREATE TRIGGER fail_claim BEFORE INSERT ON ProcessedWebhookMessages BEGIN SELECT RAISE(ABORT, 'database is locked'); END;";

    [Fact]
    public async Task FailedClaimWrite_IsNotTreatedAsAlreadyProcessed()
    {
        Sql(FailClaims);
        var ran = false;

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            NewGate().RunOnceAsync("923005", "wamid.E", () => { ran = true; return Task.CompletedTask; }, default));

        Assert.False(ran);
    }

    [Fact]
    public async Task BriefClaimFailure_IsRetried_AndTheMessageRuns()
    {
        Sql(FailClaims);
        var attempts = 0;
        var gate = NewGate(() => { if (++attempts == 2) Sql("DROP TRIGGER fail_claim;"); });
        var runs = 0;

        Assert.True(await gate.RunOnceAsync("923006", "wamid.F", () => { runs++; return Task.CompletedTask; }, default));

        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task SameSender_IsHandledOneAtATime_OtherSendersAreNotBlocked()
    {
        var gate = NewGate();
        var releaseFirst = new TaskCompletionSource();
        var firstStarted = new TaskCompletionSource();
        var secondStarted = false;

        var first = gate.RunOnceAsync("923004", "wamid.D1", async () => { firstStarted.SetResult(); await releaseFirst.Task; }, default);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = gate.RunOnceAsync("923004", "wamid.D2", () => { secondStarted = true; return Task.CompletedTask; }, default);

        // A different seller goes straight through while the first one is still busy.
        await gate.RunOnceAsync("923999", "wamid.OTHER", () => Task.CompletedTask, default).WaitAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(200);
        Assert.False(secondStarted);

        releaseFirst.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(secondStarted);
    }

    [Fact]
    public async Task Sender_lock_entry_is_removed_once_the_last_message_finishes()
    {
        var gate = NewGate();
        const string sender = "923777000111";
        var release = new TaskCompletionSource();
        var running = gate.RunOnceAsync(sender, "wamid.L1", () => release.Task, default);
        var queued = gate.RunOnceAsync(sender, "wamid.L2", () => Task.CompletedTask, default);

        Assert.True(WebhookMessageGate.IsTracked(sender));
        release.SetResult();
        await Task.WhenAll(running, queued).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(WebhookMessageGate.IsTracked(sender));
    }
}

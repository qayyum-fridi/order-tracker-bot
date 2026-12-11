using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Domain.Entities;

namespace OrderTrackerBot.Infrastructure.WhatsApp;

/// <summary>
/// Runs each inbound WhatsApp message at most once and one at a time per sender:
/// <list type="bullet">
/// <item>Per-sender lock — two quick messages from the same seller can't race on their ConversationSession (in-process only;
/// several app instances would need sticky routing or a DB lock).</item>
/// <item>Once — the message id is claimed in the DB (primary key) before handling, so Meta's redeliveries are dropped even after
/// a restart. The claim uses its own DbContext so it never flushes half-done changes from an earlier failed message.</item>
/// </list>
/// A message whose handling throws stays claimed: the seller already got the error reply and can resend.
/// A claim that cannot be written is retried, then thrown: it is a failure to report, never a duplicate.
/// </summary>
public sealed class WebhookMessageGate
{
    private const int ClaimAttempts = 3;
    private static readonly TimeSpan ClaimRetryDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// One entry per sender that is waiting or running. Users counts those holding or queued on the gate; the entry is removed
    /// when the last one leaves, so the map stays small on a long-running host (no idle semaphores pile up).
    /// </summary>
    private sealed class SenderLock
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private static readonly Dictionary<string, SenderLock> SenderLocks = new();
    private static readonly object LocksSync = new();
    private readonly IServiceScopeFactory _scopes;

    public WebhookMessageGate(IServiceScopeFactory scopes) => _scopes = scopes;

    /// <summary>True while this sender has a lock entry (a message of theirs is running or queued).</summary>
    public static bool IsTracked(string sender)
    {
        lock (LocksSync) return SenderLocks.ContainsKey(sender);
    }

    /// <summary>True while an earlier message from this sender is still being handled.</summary>
    public bool IsBusy(string sender)
    {
        lock (LocksSync) return SenderLocks.TryGetValue(sender, out var entry) && entry.Gate.CurrentCount == 0;
    }

    /// <summary>Returns false (and skips <paramref name="handle"/>) when this message id was already processed.</summary>
    public async Task<bool> RunOnceAsync(string sender, string? messageId, Func<Task> handle, CancellationToken ct)
    {
        var entry = Join(sender);
        try
        {
            await entry.Gate.WaitAsync(ct);
        }
        catch
        {
            Leave(sender, entry);
            throw;
        }
        try
        {
            if (!await TryClaimAsync(messageId, ct)) return false;
            await handle();
            return true;
        }
        finally
        {
            entry.Gate.Release();
            Leave(sender, entry);
        }
    }

    private static SenderLock Join(string sender)
    {
        lock (LocksSync)
        {
            if (!SenderLocks.TryGetValue(sender, out var entry)) SenderLocks[sender] = entry = new SenderLock();
            entry.Users++;
            return entry;
        }
    }

    private static void Leave(string sender, SenderLock entry)
    {
        lock (LocksSync)
        {
            if (--entry.Users == 0) SenderLocks.Remove(sender);
        }
    }

    private async Task<bool> TryClaimAsync(string? messageId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(messageId)) return true;
        for (var attempt = 1; ; attempt++)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
            db.ProcessedWebhookMessages.Add(new ProcessedWebhookMessage { MessageId = messageId });
            try
            {
                await db.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateException)
            {
                if (await db.ProcessedWebhookMessages.AsNoTracking().AnyAsync(p => p.MessageId == messageId, ct)) return false;
                if (attempt == ClaimAttempts) throw;
            }
            await Task.Delay(ClaimRetryDelay * attempt, ct);
        }
    }
}

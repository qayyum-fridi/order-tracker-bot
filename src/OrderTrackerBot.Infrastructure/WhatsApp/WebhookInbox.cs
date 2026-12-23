using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Domain.Entities;

namespace OrderTrackerBot.Infrastructure.WhatsApp;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WebhookMessageKind { Text, Image, Audio, Document, Flow, Unsupported, InstagramComment }

/// <summary>
/// An inbound WhatsApp message (or Instagram comment, kind <see cref="WebhookMessageKind.InstagramComment"/>) in a form that can be
/// stored and replayed after a restart. For a comment, <c>Id</c> is the comment id, <c>From</c> the IG account id.
/// </summary>
public sealed record WebhookMessage(
    string Id, WebhookMessageKind Kind, string From,
    string? Text = null, string? MediaId = null, string? Caption = null, string? FileName = null,
    string? MimeType = null, string? Json = null, string? Type = null, long? SentAt = null,
    string? CommenterId = null, string? Username = null, string? ReplyToId = null, string? TapPromptId = null,
    bool IsTap = false)
{
    public string Serialize() => JsonSerializer.Serialize(this);

    public static WebhookMessage? TryDeserialize(string json)
    {
        try { return JsonSerializer.Deserialize<WebhookMessage>(json); }
        catch (JsonException) { return null; }
    }

    public WebhookWork ToWork() => Kind switch
    {
        WebhookMessageKind.Text => new WebhookWork(From, Id, IssueCodes.InboundMessageFailed, null, true,
            (engine, ct) => engine.RunTurnAsync(From, Text, TapPromptId,
                () => engine.HandleIncomingMessageAsync(From, Text!, ct, SentAt is { } s ? DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime : null, ReplyToId), ct, IsTap)),
        WebhookMessageKind.Image => new WebhookWork(From, Id, IssueCodes.ScreenshotFailed, null, true,
            (engine, ct) => engine.RunTurnAsync(From, null, null,
                () => engine.HandleImageMessageAsync(From, MediaId!, Caption, ct, SentAt is { } imageSent ? DateTimeOffset.FromUnixTimeSeconds(imageSent).UtcDateTime : null, Id), ct)),
        WebhookMessageKind.Audio => new WebhookWork(From, Id, IssueCodes.VoiceNoteFailed, null, true,
            (engine, ct) => engine.RunTurnAsync(From, null, null,
                () => engine.HandleAudioMessageAsync(From, MediaId!, Id, ReplyToId, ct, SentAt is { } audioSent ? DateTimeOffset.FromUnixTimeSeconds(audioSent).UtcDateTime : null), ct)),
        WebhookMessageKind.Document => new WebhookWork(From, Id, IssueCodes.UnsupportedMediaReplyFailed, "media type: document", true,
            (engine, ct) => engine.RunTurnAsync(From, null, null, () => engine.HandleDocumentMessageAsync(From, MediaId!, FileName, MimeType, ct), ct)),
        WebhookMessageKind.Flow => new WebhookWork(From, Id, IssueCodes.FlowSubmissionFailed, null, true,
            (engine, ct) => engine.RunTurnAsync(From, null, null, () => engine.HandleFlowSubmissionAsync(From, Json!, ct), ct)),
        // No chat to reply in: the seller is never messaged about a failed comment (the founder gets the issue report).
        WebhookMessageKind.InstagramComment => new WebhookWork(From, Id, IssueCodes.InstagramCommentFailed, $"IG account {From}, comment {Id}", false,
            (engine, ct) => engine.HandleInstagramCommentAsync(From, Id, CommenterId, Username, Text!, MediaId, ct)),
        _ => new WebhookWork(From, Id, IssueCodes.UnsupportedMediaReplyFailed, $"media type: {Type}", false,
            (engine, ct) => engine.HandleUnsupportedMediaAsync(From, Type ?? "unknown", ct))
    };
}

public enum InboxResult { Accepted, Duplicate, QueueFull }

/// <summary>
/// The durable front door of the webhook. A message is written to <c>PendingWebhookMessages</c> (its id is the primary key, so Meta's
/// retries cannot slip in twice) BEFORE it is queued and BEFORE Meta gets its 200; the row is deleted when handling ends. If the app
/// dies in between, the rows left behind are found at the next start (see <c>WebhookWorkerService</c>) instead of the message being lost.
/// </summary>
public sealed class WebhookInbox
{
    /// <summary>How long a message id stays in memory after it was last seen: Meta's retries arrive within minutes.</summary>
    public static readonly TimeSpan SeenWindow = TimeSpan.FromMinutes(10);

    private readonly IServiceScopeFactory _scopes;
    private readonly WebhookWorkQueue _queue;
    private readonly IMemoryCache _seen;

    public WebhookInbox(IServiceScopeFactory scopes, WebhookWorkQueue queue, IMemoryCache? seen = null)
    {
        _scopes = scopes;
        _queue = queue;
        _seen = seen ?? new MemoryCache(new MemoryCacheOptions());
    }

    private static string SeenKey(string messageId) => "wa-seen:" + messageId;

    private void Remember(string messageId) =>
        _seen.Set(SeenKey(messageId), true, new MemoryCacheEntryOptions { SlidingExpiration = SeenWindow });

    public async Task<InboxResult> AcceptAsync(WebhookMessage message, CancellationToken ct = default)
    {
        // Fast path: a retry of a message seen in the last few minutes is answered from memory, with no database round-trip.
        if (_seen.TryGetValue(SeenKey(message.Id), out _)) return InboxResult.Duplicate;

        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
            db.PendingWebhookMessages.Add(new PendingWebhookMessage { MessageId = message.Id, Sender = message.From, PayloadJson = message.Serialize() });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Only a stored row proves a Meta retry. Any other failed write must surface, so Meta gets no 200 and sends it again.
                if (await db.PendingWebhookMessages.AnyAsync(m => m.MessageId == message.Id, ct))
                {
                    Remember(message.Id);
                    return InboxResult.Duplicate;
                }
                throw;
            }
        }

        Remember(message.Id);
        if (_queue.TryEnqueue(message.ToWork())) return InboxResult.Accepted;

        _seen.Remove(SeenKey(message.Id));
        await CompleteAsync(message.Id, CancellationToken.None); // refused: forget it so Meta's retry is accepted later
        return InboxResult.QueueFull;
    }

    public async Task CompleteAsync(string messageId, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        await db.PendingWebhookMessages.Where(m => m.MessageId == messageId).ExecuteDeleteAsync(ct);
    }

    public async Task<List<WebhookMessage>> LoadPendingAsync(CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var rows = await db.PendingWebhookMessages.OrderBy(m => m.CreatedAt).ToListAsync(ct);
        return rows.Select(r => WebhookMessage.TryDeserialize(r.PayloadJson)).OfType<WebhookMessage>().ToList();
    }

    /// <summary>True when handling of this message had already begun (its id was claimed) — it may have changed data, so it must not be run again.</summary>
    public async Task<bool> WasStartedAsync(string messageId, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        return await db.ProcessedWebhookMessages.AnyAsync(p => p.MessageId == messageId, ct);
    }

    /// <summary>
    /// Run once at start. Rows left from a crash/restart: a message that never began is queued again; one that had begun is not re-run
    /// (it may already have saved an order) — <paramref name="interrupted"/> tells the seller, then its row is removed.
    /// </summary>
    /// <summary>
    /// Deletes pending rows whose payload can no longer be read (corrupt, or written in an older format). They can never be handled, and
    /// left in place they would be skipped on every start. Returns how many were removed.
    /// </summary>
    public async Task<int> DropUnreadableAsync(CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var unreadable = (await db.PendingWebhookMessages.ToListAsync(ct))
            .Where(r => WebhookMessage.TryDeserialize(r.PayloadJson) is null)
            .Select(r => r.MessageId)
            .ToList();
        if (unreadable.Count == 0) return 0;
        await db.PendingWebhookMessages.Where(m => unreadable.Contains(m.MessageId)).ExecuteDeleteAsync(ct);
        return unreadable.Count;
    }

    public async Task<(int Requeued, int Interrupted)> RecoverAsync(Func<WebhookMessage, Task> interrupted, CancellationToken ct = default)
    {
        int requeued = 0, cutOff = 0;
        foreach (var message in await LoadPendingAsync(ct))
        {
            if (await WasStartedAsync(message.Id, ct))
            {
                // A seller who could not be told must not stop the recovery of the messages after theirs: the row is closed and the loop goes on.
                try { await interrupted(message); }
                catch (Exception) when (!ct.IsCancellationRequested) { }
                finally { await CompleteAsync(message.Id, CancellationToken.None); }
                cutOff++;
            }
            else if (_queue.TryEnqueue(message.ToWork())) requeued++; // the row stays until the worker finishes it
        }
        return (requeued, cutOff);
    }
}

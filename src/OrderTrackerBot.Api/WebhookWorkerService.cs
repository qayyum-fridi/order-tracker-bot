using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.WhatsApp;

namespace OrderTrackerBot.Api;

/// <summary>
/// Handles queued WhatsApp messages and Instagram comments outside the webhook request, so a slow AI call can no longer make Meta time
/// out and retry, and a dropped connection can no longer cancel a message half-way. Each message gets its own scope and its own timeout, and goes
/// through <see cref="WebhookMessageGate"/> exactly as before (per-sender lock + message-id claim). When a message ends, its
/// pending row is deleted. At start, rows left over from a crash or restart are recovered: a message that never started is queued
/// again; one that had already started is NOT re-run (it may have saved an order) — the seller is asked to send it again.
/// </summary>
public sealed class WebhookWorkerService : BackgroundService
{
    private static readonly TimeSpan MessageTimeout = TimeSpan.FromMinutes(3);
    // A voice note is a download, one transcription and a few short model calls (each capped well under 30 s): past this it is stuck, and holding the
    // seller's lane would delay their next message (a Save tap) by the rest of MessageTimeout.
    private static readonly TimeSpan VoiceMessageTimeout = TimeSpan.FromSeconds(90);

    private readonly WebhookWorkQueue _queue;
    private readonly WebhookInbox _inbox;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<WebhookWorkerService> _logger;

    public WebhookWorkerService(WebhookWorkQueue queue, WebhookInbox inbox, IServiceScopeFactory scopes, ILogger<WebhookWorkerService> logger)
    {
        _queue = queue;
        _inbox = inbox;
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverAsync(stoppingToken);
        await Task.WhenAll(Enumerable.Range(0, WebhookWorkQueue.Lanes).Select(lane => Task.Run(() => RunLaneAsync(lane, stoppingToken), CancellationToken.None)));
    }

    private async Task RecoverAsync(CancellationToken stoppingToken)
    {
        try
        {
            var dropped = await _inbox.DropUnreadableAsync(stoppingToken);
            if (dropped > 0)
                _logger.LogWarning("Removed {Dropped} unreadable WhatsApp message rows left by an earlier run", dropped);
            var (requeued, interrupted) = await _inbox.RecoverAsync(HandleInterruptedAsync, stoppingToken);
            if (requeued + interrupted > 0)
                _logger.LogWarning("Recovered WhatsApp messages from the last run: {Requeued} queued again, {Interrupted} cut off mid-way (sellers asked to resend)", requeued, interrupted);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Could not recover pending WhatsApp messages");
        }
    }

    private async Task HandleInterruptedAsync(WebhookMessage message)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            if (message.Kind == WebhookMessageKind.InstagramComment)
            {
                // No WhatsApp chat behind a comment (From is the IG account id): nobody to ask, so the founder is told instead.
                await scope.ServiceProvider.GetRequiredService<IIssueReporter>().ReportAsync(
                    IssueCodes.InstagramCommentFailed, null, $"IG account {message.From}, comment {message.Id} cut off by a restart; not re-run");
                return;
            }

            await scope.ServiceProvider.GetRequiredService<ConversationEngine>()
                .SendInterruptedNoticeAsync(message.From, message.Kind == WebhookMessageKind.Audio);
            await scope.ServiceProvider.GetRequiredService<IIssueReporter>().ReportAsync(
                IssueCodes.WebhookMessageInterrupted, message.From, $"{message.Kind} message {message.Id}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not ask {From} to resend an interrupted message", message.From);
        }
    }

    private async Task RunLaneAsync(int lane, CancellationToken stoppingToken)
    {
        var reader = _queue.Reader(lane);
        try
        {
            await foreach (var work in reader.ReadAllAsync(stoppingToken))
                await ProcessAsync(work);
        }
        catch (OperationCanceledException) { }

        var left = 0;
        while (reader.TryRead(out _)) left++;
        if (left > 0) _logger.LogWarning("Webhook lane {Lane} stopped with {Count} message(s) still queued; they are recovered at the next start", lane, left);
    }

    // A sender who sends several messages while one is still being handled gets the waiting notice once, not once per message.
    private static readonly TimeSpan WaitingNoticeEvery = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, DateTime> _lastWaitingNotice = new();

    private bool ShouldSayWaiting(string sender)
    {
        var now = DateTime.UtcNow;
        var last = _lastWaitingNotice.GetOrAdd(sender, DateTime.MinValue);
        if (now - last < WaitingNoticeEvery) return false;
        _lastWaitingNotice[sender] = now;
        return true;
    }

    private async Task ProcessAsync(WebhookWork work)
    {
        // Not tied to the app-stopping token: the message in hand is finished (bounded by its own timeout) before the lane stops.
        // The message's own time (MessageTimeout) starts when it gets the sender's lock, not when it was queued: behind a slow note of the same seller it
        // would otherwise lose part of its budget (or all of it) while it only waited. The wait itself is still bounded.
        using var timeout = new CancellationTokenSource(MessageTimeout + MessageTimeout);
        var ct = timeout.Token;
        using var scope = _scopes.CreateScope();
        var engine = scope.ServiceProvider.GetRequiredService<ConversationEngine>();
        // Flows into every await below, so the AI HTTP handler records each call of this message on its trace.
        ConversationTrace.Current = engine.Trace;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var gate = scope.ServiceProvider.GetRequiredService<WebhookMessageGate>();
            if (gate.IsBusy(work.From) && ShouldSayWaiting(work.From))
                await engine.SendWaitingNoticeAsync(work.From, CancellationToken.None);
            await gate.RunOnceAsync(work.From, work.MessageId, () => { timeout.CancelAfter(work.FailureCode.Code == IssueCodes.VoiceNoteFailed.Code ? VoiceMessageTimeout : MessageTimeout); return work.Handle(engine, ct); }, ct);
            if (clock.ElapsedMilliseconds > 3000)
                _logger.LogWarning("Slow WhatsApp message from {From}: handled in {Ms} ms", work.From, clock.ElapsedMilliseconds);
            else
                _logger.LogInformation("WhatsApp message from {From} handled in {Ms} ms", work.From, clock.ElapsedMilliseconds);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Not a system fault: another change won the race for a record this message was writing. The failed save changed nothing;
            // the message is finished (not retried) and the seller is asked to send the command again.
            _logger.LogWarning(ex, "Concurrent change while handling inbound WhatsApp message from {From}", work.From);
            engine.Trace.Failed(ex);
            try { await engine.SendChangedRecordNoticeAsync(work.From, CancellationToken.None); }
            catch (Exception noticeEx) { _logger.LogWarning(noticeEx, "Could not send change notice to {From}", work.From); }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process inbound WhatsApp message from {From} ({Code})", work.From, work.FailureCode.Code);
            engine.Trace.Failed(ex);
            try
            {
                var issues = scope.ServiceProvider.GetRequiredService<IIssueReporter>();
                await issues.ReportAsync(work.FailureCode, work.From, work.FailureDetail, ex, CancellationToken.None);
                if (work.NotifySellerOnFailure)
                {
                    // A fresh scope: this message's DbContext may hold half-made changes that must not be saved.
                    using (var recovery = _scopes.CreateScope())
                        await recovery.ServiceProvider.GetRequiredService<ConversationEngine>().RecoverAfterFailureAsync(work.From, CancellationToken.None);
                    await engine.SendSystemErrorAsync(work.From, work.FailureCode.Code, CancellationToken.None);
                }
            }
            catch (Exception reportEx)
            {
                _logger.LogWarning(reportEx, "Could not report failure for message from {From}", work.From);
            }
        }
        finally
        {
            // Stage 9: one trace row per message, written in its own scope so a failed write cannot touch the message's own work.
            try
            {
                using var traceScope = _scopes.CreateScope();
                var traceDb = traceScope.ServiceProvider.GetRequiredService<IAppDbContext>();
                var tracedAt = DateTime.UtcNow;
                traceDb.PipelineTraces.Add(engine.Trace.ToRow(tracedAt));
                traceDb.AiCallLogs.AddRange(engine.Trace.ToAiCallRows(tracedAt));
                await traceDb.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not record the trace for a message from {From}", work.From); }

            // Done (or failed and already reported): the message must not be recovered again.
            if (work.MessageId is not null)
            {
                try { await _inbox.CompleteAsync(work.MessageId); }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not clear pending message {Id}", work.MessageId); }
            }
        }
    }
}

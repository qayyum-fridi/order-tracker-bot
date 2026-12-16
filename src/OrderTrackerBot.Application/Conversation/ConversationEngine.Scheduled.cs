using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

// Proactive messages: the weekly summary (screen 9, Sunday evening PKT) and the trial-ending reminder (screen 1d).
public partial class ConversationEngine
{
    /// <summary>Pakistan Standard Time, UTC+5 with no DST.</summary>
    private static readonly TimeSpan PakistanOffset = TimeSpan.FromHours(5);

    /// <summary>Called periodically by a background service; each message goes out at most once per seller.</summary>
    public async Task RunScheduledJobsAsync(DateTime utcNow, CancellationToken ct = default)
    {
        // The weekly summary goes out on Sunday from 19:00 to midnight, Pakistan time. A marker since Monday 00:00 means this week is done.
        var local = utcNow + PakistanOffset;
        var inWeeklyWindow = local.DayOfWeek == DayOfWeek.Sunday && local.Hour >= 19;
        var weekStartUtc = local.Date.AddDays(-(((int)local.DayOfWeek + 6) % 7)) - PakistanOffset;
        var weekEndUtc = local.Date.AddHours(19) - PakistanOffset; // used only inside the window

        // Meta stops redelivering well within a day; a week of message-id claims keeps the dedupe table small.
        try
        {
            var cutoff = utcNow.AddDays(-7);
            await _db.ProcessedWebhookMessages.Where(m => m.ProcessedAt < cutoff).ExecuteDeleteAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await ReportScheduledIssueAsync(null, "purge processed webhook ids", ex, ct);
        }

        var sellers = await _db.Sellers.Where(s => s.OnboardingComplete && s.Status == SellerStatus.Active).ToListAsync(ct);
        foreach (var seller in sellers)
        {
            try
            {
                if (inWeeklyWindow && (seller.LastWeeklySummaryAt is null || seller.LastWeeklySummaryAt < weekStartUtc)
                    && seller.CreatedAt < weekStartUtc && await WeeklySummaryWantedAsync(seller, weekEndUtc, utcNow, ct))
                {
                    // Atomic claim, committed before the send: only the run whose UPDATE still sees last week's marker sends — never twice, even with two instances or a crash.
                    var id = seller.Id;
                    var claimed = await _db.Sellers
                        .Where(s => s.Id == id && (s.LastWeeklySummaryAt == null || s.LastWeeklySummaryAt < weekStartUtc))
                        .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastWeeklySummaryAt, utcNow), ct);
                    if (claimed == 1)
                    {
                        seller.LastWeeklySummaryAt = utcNow;
                        await SendWeeklySummaryAsync(seller, weekEndUtc, ct);
                        // Once a week: keep a copy of the records outside the bot. Only inside the window: a late reminder is noise, so it is not kept.
                        if (await WithinServiceWindowAsync(seller, ct)) await ReplyAsync(seller, MessageTemplates.Get("scheduled.export.reminder"), ct);
                    }
                }

                if (BillingApplies(seller) && seller.SubscriptionActiveUntil is null && seller.TrialReminderSentAt is null
                    && seller.TrialEndsAt is { } end && end > utcNow && end - utcNow <= TimeSpan.FromDays(2))
                {
                    var id = seller.Id;
                    var claimed = await _db.Sellers
                        .Where(s => s.Id == id && s.TrialReminderSentAt == null)
                        .ExecuteUpdateAsync(u => u.SetProperty(s => s.TrialReminderSentAt, utcNow), ct);
                    if (claimed == 1) await SendTrialEndingReminderAsync(seller, ct);
                }

                if (_features.DailyCloseNudge) await TrySendDailyCloseAsync(seller, utcNow, ct);
                await AddRecurringExpensesAsync(seller, utcNow, ct);

                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // One seller's failure must not stop everyone else's weekly summary.
                await ReportScheduledIssueAsync(seller.WhatsAppPhoneNumber, $"seller {seller.Id}", ex, ct);
            }
        }
    }

    /// <summary>
    /// On the 1st of the month (Pakistan time), each monthly expense ("kiraya har mahine 15000") is written once for that month,
    /// guarded by a dated key in the processed-message table; the seller is told (now, or with their next message).
    /// </summary>
    private async Task AddRecurringExpensesAsync(Seller seller, DateTime utcNow, CancellationToken ct)
    {
        var local = utcNow + PakistanOffset;
        if (local.Day != 1) return;
        var json = seller.Session?.ContextJson
                   ?? await _db.Sessions.AsNoTracking().Where(s => s.SellerId == seller.Id).Select(s => s.ContextJson).FirstOrDefaultAsync(ct);
        if (SessionContextData.FromJson(json).RecurringExpenses is not { Count: > 0 } monthly) return;
        foreach (var r in monthly)
        {
            var key = $"recurring:{seller.Id}:{local:yyyy-MM}:{(r.IsWage ? "wage:" : "")}{r.Note}";
            if (key.Length > 200 || await _db.ProcessedWebhookMessages.AnyAsync(m => m.MessageId == key, ct)) continue;
            _db.ProcessedWebhookMessages.Add(new ProcessedWebhookMessage { MessageId = key, ProcessedAt = utcNow });
            // Written like a typed entry, with its undo record, so "undo" removes exactly this one.
            if (r.IsWage)
            {
                var wage = new WageEntry { SellerId = seller.Id, WorkerName = r.Note, Amount = r.Amount };
                _db.WageEntries.Add(wage);
                await _db.SaveChangesAsync(ct);
                _db.ActionLogs.Add(new ActionLog { SellerId = seller.Id, ActionType = ActionType.WageLogged, PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { WageId = wage.Id }) });
            }
            else
            {
                var expense = new Expense { SellerId = seller.Id, Amount = r.Amount, Category = ExpenseCategoryOf(r.Note), Note = r.Note, CreatedAt = utcNow };
                _db.Expenses.Add(expense);
                await _db.SaveChangesAsync(ct);
                _db.ActionLogs.Add(new ActionLog { SellerId = seller.Id, ActionType = ActionType.ExpenseAdded, PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { ExpenseId = expense.Id }) });
            }
            await _db.SaveChangesAsync(ct);
            await ProactiveReplyAsync(seller, MessageTemplates.Get("scheduled.recurring.added", r.IsWage ? $"{r.Note} ki tankhwah" : r.Note, Formatters.Money(r.Amount)), ct);
        }
    }

    private static readonly TimeSpan DailyCloseHourLocal = TimeSpan.FromHours(21);

    /// <summary>
    /// 9 pm Pakistan time: a seller who logged an order or an expense today gets today's close, then a tap for money still owed.
    /// Once a day (a dated key in the processed-message table, purged after a week) and only inside the 24-hour window: an old close next morning is noise, so it is not kept.
    /// </summary>
    private async Task TrySendDailyCloseAsync(Seller seller, DateTime utcNow, CancellationToken ct)
    {
        var local = utcNow + PakistanOffset;
        // The seller's own hour ("hisaab time 10"), else 9 pm.
        var json = seller.Session?.ContextJson
                   ?? await _db.Sessions.AsNoTracking().Where(s => s.SellerId == seller.Id).Select(s => s.ContextJson).FirstOrDefaultAsync(ct);
        var closeAt = SessionContextData.FromJson(json).DailyCloseHour is { } hour ? TimeSpan.FromHours(hour) : DailyCloseHourLocal;
        if (local.TimeOfDay < closeAt) return;
        var dayStartUtc = local.Date - PakistanOffset;
        var dayEndUtc = dayStartUtc.AddDays(1);
        var key = $"dayclose:{seller.Id}:{local:yyyy-MM-dd}";
        if (await _db.ProcessedWebhookMessages.AnyAsync(m => m.MessageId == key, ct)) return;

        var busy = await _db.Orders.AnyAsync(o => o.SellerId == seller.Id && o.CreatedAt >= dayStartUtc && o.CreatedAt < dayEndUtc, ct)
                   || await _db.Expenses.AnyAsync(x => x.SellerId == seller.Id && x.CreatedAt >= dayStartUtc && x.CreatedAt < dayEndUtc, ct);
        if (!busy || !await WithinServiceWindowAsync(seller, ct)) return;

        _db.ProcessedWebhookMessages.Add(new ProcessedWebhookMessage { MessageId = key, ProcessedAt = utcNow });
        await _db.SaveChangesAsync(ct);

        var (text, _, _) = await BuildTodaysSummaryAsync(seller, null, ct);
        await ReplyAsync(seller, MessageTemplates.Get("scheduled.dayclose", text), ct);

        var owed = await _db.Orders.Where(o => o.SellerId == seller.Id && o.PaymentStatus == PaymentStatus.Unpaid
                && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .ToListAsync(ct);
        if (owed.Count == 0) return;
        await SendChoicesAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get("scheduled.dayclose.owed", owed.Count, Formatters.Money(owed.Sum(OrderMoney.Balance))),
            new[] { new ChoiceOption("Paisa lena hai", "unpaid orders"), new ChoiceOption("Rozana", "rozana") }, ct);
    }

    private Task ReportScheduledIssueAsync(string? phone, string detail, Exception ex, CancellationToken ct) =>
        _issues?.ReportAsync(Abstractions.IssueCodes.ScheduledJobFailed, phone, detail, ex, ct) ?? Task.CompletedTask;

    /// <summary>WhatsApp accepts free-form text only within 24 hours of the seller's last message.</summary>
    private async Task<bool> WithinServiceWindowAsync(Seller seller, CancellationToken ct)
    {
        var lastInbound = await _db.MessageLogs.AsNoTracking()
            .Where(m => m.Phone == seller.WhatsAppPhoneNumber && m.Direction == "inbound")
            .OrderByDescending(m => m.Id).Select(m => (DateTime?)m.CreatedAt).FirstOrDefaultAsync(ct);
        return lastInbound is { } at && DateTime.UtcNow - at < TimeSpan.FromHours(24);
    }

    /// <summary>Sends a proactive text now inside the window; outside it the text waits for the seller's next message (see <see cref="SendPendingNoticesAsync"/>).</summary>
    private async Task ProactiveReplyAsync(Seller seller, string text, CancellationToken ct)
    {
        if (await WithinServiceWindowAsync(seller, ct)) await ReplyAsync(seller, text, ct);
        else await QueueProactiveNoticeAsync(seller, text, ct);
    }

    /// <summary>
    /// Keeps the text in the seller's session. Meta would refuse it after the window, so the reminder used to be lost for good.
    /// The session is saved with the scheduler's own SaveChanges. Only the last few are kept, so a long gap cannot grow the session without limit.
    /// </summary>
    private async Task QueueProactiveNoticeAsync(Seller seller, string text, CancellationToken ct)
    {
        // Loaded only now, not with the seller list: a copy read at the start of a long run could overwrite what the chat saved since.
        seller.Session ??= await _db.Sessions.FirstOrDefaultAsync(s => s.SellerId == seller.Id, ct);
        if (seller.Session is null)
        {
            _logger?.LogWarning("Proactive message for seller {SellerId} not kept: no session", seller.Id);
            return;
        }
        var ctx = SessionContextData.FromJson(seller.Session.ContextJson);
        ctx.PendingNotices = (ctx.PendingNotices ?? new List<string>()).Append(text).TakeLast(MaxPendingNotices).ToList();
        seller.Session.ContextJson = ctx.ToJson();
        _logger?.LogInformation("Proactive message for seller {SellerId} kept until the next message (outside the 24-hour window)", seller.Id);
    }

    private const int MaxPendingNotices = 5;

    /// <summary>The seller has just written, so the window is open: the proactive messages kept for them go out first, with a heading.</summary>
    private async Task SendPendingNoticesAsync(Seller seller, CancellationToken ct)
    {
        if (seller.Session is null) return;
        var ctx = SessionContextData.FromJson(seller.Session.ContextJson);
        if (ctx.PendingNotices is not { Count: > 0 } notices) return;
        ctx.PendingNotices = null;
        seller.Session.ContextJson = ctx.ToJson();
        foreach (var notice in notices)
            await ReplyAsync(seller, MessageTemplates.Get("scheduled.003", notice), ct);
    }

    /// <summary>Checked before the week is claimed, so a seller who is mid-chat now can still get the summary on a later tick.</summary>
    private async Task<bool> WeeklySummaryWantedAsync(Seller seller, DateTime weekEndUtc, DateTime utcNow, CancellationToken ct)
    {
        var since = weekEndUtc.AddDays(-7); // the same range the summary reports on
        if (!await _db.Orders.AnyAsync(o => o.SellerId == seller.Id && o.CreatedAt >= since && o.CreatedAt < weekEndUtc, ct)) return false;
        var chattingSince = utcNow.AddMinutes(-15);
        return !await _db.MessageLogs.AnyAsync(m => m.Phone == seller.WhatsAppPhoneNumber && m.Direction == "inbound" && m.CreatedAt > chattingSince, ct);
    }

    private async Task SendWeeklySummaryAsync(Seller seller, DateTime weekEndUtc, CancellationToken ct)
    {
        var since = weekEndUtc.AddDays(-7);
        var orders = await _db.Orders.Include(o => o.Items)
            .Where(o => o.SellerId == seller.Id && o.CreatedAt >= since && o.CreatedAt < weekEndUtc)
            .ToListAsync(ct);

        if (orders.Count == 0)
        {
            await ProactiveReplyAsync(seller, MessageTemplates.Get("scheduled.001", seller.BusinessName), ct);
            return;
        }

        var active = orders.Where(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned).ToList();
        var top = active.SelectMany(o => o.Items).GroupBy(i => i.ProductNameSnapshot)
            .Select(g => new { Name = g.Key, Orders = g.Select(i => i.OrderId).Distinct().Count() })
            .OrderByDescending(g => g.Orders).FirstOrDefault();

        // Counter returns in the same week come off the sales total (they are not in the orders above).
        var counterReturns = await CounterReturnsInRangeAsync(seller, since, weekEndUtc, ct);
        var netSales = active.Sum(o => o.Total) - counterReturns.Amount;
        var returnsLine = counterReturns.Count > 0 ? MessageTemplates.Get("counter-return.007", counterReturns.Count, Formatters.Money(counterReturns.Amount)) : "";

        var text = MessageTemplates.Get("scheduled.002", seller.BusinessName, orders.Count, orders.Count(o => o.Status == OrderStatus.Delivered), orders.Count(o => o.Status == OrderStatus.Pending), orders.Count(o => o.Status == OrderStatus.Cancelled), orders.Count(o => o.Status == OrderStatus.Returned), (top is null ? "" : $"Top product: {top.Name} ({top.Orders} orders)\n"), Formatters.Money(netSales), (active.Sum(o => o.TaxWithheld) is > 0 and var withheld ? $"Tax withheld by courier/gateway: {Formatters.Money(withheld)}\n" : "") + returnsLine);

        if (await WithinServiceWindowAsync(seller, ct))
        {
            await ReplyAsync(seller, text, ct);
            return;
        }

        // Outside the 24-hour window only the approved weekly_summary template reaches the seller. Its body already says "Rs.", so the total is sent as a bare number.
        var total = netSales.ToString("#,0.##", CultureInfo.InvariantCulture);
        var sent = await _sender.SendTemplateMessageAsync(seller.WhatsAppPhoneNumber,
            new[] { active.Count.ToString(CultureInfo.InvariantCulture), total }, WhatsAppTemplateKeys.Weekly, ct);
        if (!sent) await QueueProactiveNoticeAsync(seller, text, ct);
    }
}

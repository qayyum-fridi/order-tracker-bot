using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

// Screens 1c-1f: 14-day free trial, then Basic/Pro paid by JazzCash/Easypaisa to the founder and confirmed with "paid".
public partial class ConversationEngine
{
    private static readonly Regex PlanChoice = new(@"^(?:1️⃣\s*|2️⃣\s*)?(basic|pro)\b.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PaidWord = new(@"^(paid|payment\s+done|pay\s+kar\s+diya|bhej\s+diya)[.!]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Pro-only commands (mockup 1d: "Pro - + loyalty, discounts, reports"). Trial users get everything.
    private static readonly HashSet<CommandKind> ProOnlyCommands = new()
    {
        CommandKind.CreateDiscount, CommandKind.DiscountList, CommandKind.CreateLoyalty, CommandKind.LoyalCustomers,
        CommandKind.TrendingProducts, CommandKind.SlowMovers, CommandKind.Broadcast, CommandKind.CampaignStatus,
        CommandKind.DiscountPerformance
    };

    /// <summary>
    /// False when billing is off, when the seller is on the <see cref="SubscriptionPlan.Free"/> plan (granted by the admin API),
    /// or when this seller is one of the first <see cref="BillingOptions.FreeSellerLimit"/> sellers (by id): they are free for good
    /// and never see a trial, plan, reminder or Pro-only message.
    /// </summary>
    private bool BillingApplies(Seller seller) =>
        _billing.Enabled
        && seller.Plan != SubscriptionPlan.Free
        && !(_billing.FreeSellerLimit > 0 && seller.Id > 0 && seller.Id <= _billing.FreeSellerLimit);

    /// <summary>Free tier (not billed) gets the free USD budget per rolling hour; trial and paid sellers get the paid one.</summary>
    private decimal UsageBudgetUsd(Seller seller) =>
        BillingApplies(seller) ? _mediaLimiter!.Options.PaidUsdPerHour : _mediaLimiter!.Options.FreeUsdPerHour;

    /// <summary>Records one text, voice or image use against the seller's hourly caps. Always true when no limiter is configured.</summary>
    private bool TryTakeUsage(Seller seller, string phone, MediaKind kind, out UsageDecision decision, out TimeSpan wait)
    {
        decision = UsageDecision.Allowed;
        wait = TimeSpan.Zero;
        if (_mediaLimiter is null) return true;
        decision = _mediaLimiter.Consume(phone, kind, UsageBudgetUsd(seller), out wait);
        return decision == UsageDecision.Allowed;
    }

    /// <summary>Gives back a use taken by <see cref="TryTakeUsage"/> when the message ended without a paid call (too short, duplicate, failed download).</summary>
    private void RefundUsage(string phone, MediaKind kind) => _mediaLimiter?.Refund(phone, kind);

    private string UsageLimitText(Seller seller, MediaKind kind, UsageDecision decision, TimeSpan wait)
    {
        var limiter = _mediaLimiter!;
        var minutes = Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes));
        if (decision == UsageDecision.BudgetLimit)
            return MessageTemplates.Get("usage.004", UsageBudgetUsd(seller).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), minutes);

        var key = kind switch { MediaKind.Text => "usage.001", MediaKind.Voice => "usage.002", _ => "usage.003" };
        return MessageTemplates.Get(key, limiter.LimitFor(kind), minutes);
    }

    private bool HasAccess(Seller seller, DateTime now) =>
        !BillingApplies(seller)
        || seller.SubscriptionActiveUntil > now
        || seller.TrialEndsAt is null
        || seller.TrialEndsAt > now;

    private void StartTrial(Seller seller)
    {
        if (BillingApplies(seller) && seller.TrialEndsAt is null)
            seller.TrialEndsAt = DateTime.UtcNow.Date.AddDays(_billing.TrialDays);
    }

    private string TrialStartedText(Seller seller) =>
        BillingApplies(seller) && seller.TrialEndsAt is { } end
            ? "\n" + MessageTemplates.Get("onboarding.trial", _billing.TrialDays, end.ToString("d MMMM", System.Globalization.CultureInfo.InvariantCulture)) + "\n"
            : "";

    private string[] PlanButtons => new[] { $"Basic - Rs.{_billing.BasicPrice:0}", $"Pro - Rs.{_billing.ProPrice:0}" };

    private string PlansText =>
        $"1️⃣ Basic - Rs.{_billing.BasicPrice:0}/month (orders, tracking, COD)\n" +
        $"2️⃣ Pro - Rs.{_billing.ProPrice:0}/month (+ loyalty, discounts, reports)";

    /// <summary>Returns true when the message was fully handled by billing (plan choice, "paid", or access paused).</summary>
    private async Task<bool> TryHandleBillingAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        if (!BillingApplies(seller)) return false;
        var now = DateTime.UtcNow;
        StartTrial(seller); // sellers onboarded before billing existed start their trial on their next message

        var trimmed = message.Trim();
        var plan = PlanChoice.Match(trimmed);
        var askedToSubscribe = CommandParser.TryParse(trimmed)?.Kind == CommandKind.Subscribe;

        if (plan.Success && (session.State == ConversationState.AwaitingSubscriptionPayment || !HasAccess(seller, now) || trimmed.Contains("rs", StringComparison.OrdinalIgnoreCase)))
        {
            ctx.SelectedPlan = plan.Groups[1].Value.Equals("pro", StringComparison.OrdinalIgnoreCase) ? nameof(SubscriptionPlan.Pro) : nameof(SubscriptionPlan.Basic);
            SetState(session, ConversationState.AwaitingSubscriptionPayment);
            var price = ctx.SelectedPlan == nameof(SubscriptionPlan.Pro) ? _billing.ProPrice : _billing.BasicPrice;
            var payTo = string.IsNullOrWhiteSpace(_billing.PaymentNumber)
                ? "(payment number jald bheja jayega)"
                : $"JazzCash/Easypaisa: {_billing.PaymentNumber}\n({_billing.PaymentName})";
            await ReplyAsync(seller,
                MessageTemplates.Get("billing.001", ctx.SelectedPlan, $"{price:0}", payTo), ct);
            return true;
        }

        if (session.State == ConversationState.AwaitingSubscriptionPayment && PaidWord.IsMatch(trimmed) && ctx.SelectedPlan is { } selected)
        {
            seller.Plan = Enum.Parse<SubscriptionPlan>(selected);
            var from = seller.SubscriptionActiveUntil > now ? seller.SubscriptionActiveUntil.Value : now;
            seller.SubscriptionActiveUntil = from.AddMonths(1);
            ctx.SelectedPlan = null;
            SetState(session, ConversationState.Idle);
            await ReplyAsync(seller, MessageTemplates.Get("billing.002", $"{seller.SubscriptionActiveUntil:d MMMM}"), ct);
            await _founderAlerts.NotifyAsync(seller.Id,
                $"[{seller.BusinessName}] says PAID for {seller.Plan} ({seller.WhatsAppPhoneNumber}) — verify the transfer.", ct);
            return true;
        }

        if (askedToSubscribe)
        {
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
                MessageTemplates.Get("billing.003", PlansText), PlanButtons, ct);
            return true;
        }

        // A seller whose trial ended can still ask for a person (often exactly to ask about the plans). It is answered here and nothing else
        // runs, so the exemption cannot reach any other handler.
        if (!HasAccess(seller, now) && CommandParser.TryParse(trimmed) is { Kind: CommandKind.SupportContact } contact)
        {
            await HandleSupportContactAsync(seller, ctx, contact, ct);
            return true;
        }

        if (!HasAccess(seller, now))
        {
            var what = seller.SubscriptionActiveUntil is null ? "free trial" : "subscription";
            await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
                MessageTemplates.Get("billing.004", what, $"{_billing.BasicPrice:0}", $"{_billing.ProPrice:0}"), PlanButtons, ct);
            return true;
        }

        if (session.State == ConversationState.AwaitingSubscriptionPayment)
            SetState(session, ConversationState.Idle); // moved on without paying; keep working normally

        return false;
    }

    private bool IsBlockedByPlan(Seller seller, CommandKind kind) =>
        BillingApplies(seller) && seller.Plan == SubscriptionPlan.Basic && seller.SubscriptionActiveUntil > DateTime.UtcNow
        && ProOnlyCommands.Contains(kind);

    private Task SendProOnlyAsync(Seller seller, CancellationToken ct) =>
        _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get("billing.005", $"{_billing.ProPrice:0}"), new[] { PlanButtons[1] }, ct);

    /// <summary>Screen 1d, sent by the scheduler 2 days before the trial ends.</summary>
    private async Task SendTrialEndingReminderAsync(Seller seller, CancellationToken ct)
    {
        var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var orders = await _db.Orders.Where(o => o.SellerId == seller.Id && o.CreatedAt >= monthStart && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned).ToListAsync(ct);
        var customers = await _db.Customers.CountAsync(c => c.SellerId == seller.Id && c.DeletedAt == null, ct);
        var daysLeft = Math.Max(1, (int)Math.Ceiling((seller.TrialEndsAt!.Value - DateTime.UtcNow).TotalDays));

        var reminder = MessageTemplates.Get("billing.006", daysLeft, orders.Count, Formatters.Money(orders.Sum(o => o.Total)), customers, PlansText);
        // Buttons are a session message too: outside the 24-hour window the same text waits for the seller's next message, as plain text.
        if (await WithinServiceWindowAsync(seller, ct)) await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, reminder, PlanButtons, ct);
        else await QueueProactiveNoticeAsync(seller, reminder, ct);
        seller.TrialReminderSentAt = DateTime.UtcNow;
    }
}

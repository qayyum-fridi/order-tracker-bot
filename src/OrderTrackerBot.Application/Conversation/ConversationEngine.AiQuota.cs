using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Application.Time;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// Section "AiQuotas": AI units a seller may use per Pakistan-time calendar month, by plan. 0 = unlimited.
/// Typed commands, buttons, list taps and bare YES / NO / numbers cost nothing. An AI-read text costs 1 unit; a voice note costs 2 units
/// (its transcript and its reading), taken before the download.
/// </summary>
public sealed class AiQuotaOptions
{
    public const string SectionName = "AiQuotas";

    public int Trial { get; set; } = 150;
    public int Basic { get; set; } = 250;
    public int Pro { get; set; } = 600;
    /// <summary>Sellers who are not billed (the free tier, or billing off).</summary>
    public int Free { get; set; } = 250;
}

// Monthly AI unit quota. Shares the period roll with the picture quota (ImagePeriodStart). With no options set nothing is metered or refused,
// so the unit tests that do not configure it keep the plain behaviour.
public partial class ConversationEngine
{
    private readonly AiQuotaOptions? _aiQuota;

    /// <summary>Units for one voice note: its transcript and the reading of it. Taken before the download; the transcript takes no text unit.</summary>
    internal const int VoiceAiUnits = 2;
    /// <summary>Units for one AI reading of a text.</summary>
    internal const int TextReadUnits = 1;

    /// <summary>True once the current message has taken its text unit, so one message never takes two (the model-first call and the order reader both read it).</summary>
    private bool _aiTextChargedThisTurn;

    private int AiQuotaLimit(Seller seller)
    {
        var quota = _aiQuota!;
        if (!BillingApplies(seller)) return quota.Free;
        return seller.Plan switch
        {
            SubscriptionPlan.Pro => quota.Pro,
            SubscriptionPlan.Basic => quota.Basic,
            SubscriptionPlan.Free => quota.Free,
            _ => quota.Trial
        };
    }

    /// <summary>Takes units when the month's quota is not yet used up. A unit taken once is never refused again within the same step.</summary>
    private async Task<bool> TakeAiUnitsAsync(Seller seller, int units, CancellationToken ct)
    {
        if (_aiQuota is null) return true;
        RollImagePeriod(seller);
        var limit = AiQuotaLimit(seller);
        if (limit > 0 && seller.AiUnitsUsed >= limit) return false;
        seller.AiUnitsUsed += units;
        await WarnAiQuotaAsync(seller, limit, ct);
        return true;
    }

    /// <summary>
    /// The text unit for one AI reading of the current message. False = the quota is used up: the caller answers with <see cref="AiQuotaGuideText"/>
    /// and makes no model call. A second call in the same message is free.
    /// </summary>
    private async Task<bool> ChargeAiTextAsync(Seller seller, CancellationToken ct)
    {
        if (_aiQuota is null || _aiTextChargedThisTurn) return true;
        if (!await TakeAiUnitsAsync(seller, TextReadUnits, ct)) return false;
        _aiTextChargedThisTurn = true;
        return true;
    }

    /// <summary>Gives a voice note's units back when the note ended without a read (too short or long, a repeat, or no download).</summary>
    private void GiveBackVoiceAiUnits(Seller seller)
    {
        if (_aiQuota is null) return;
        seller.AiUnitsUsed = Math.Max(0, seller.AiUnitsUsed - VoiceAiUnits);
    }

    /// <summary>Sent once a month, when 80% of the AI quota is used. Sent on its own, never in place of an answer.</summary>
    private async Task WarnAiQuotaAsync(Seller seller, int limit, CancellationToken ct)
    {
        if (limit <= 0 || seller.AiQuotaWarnedAt is not null || seller.AiUnitsUsed * 100 < limit * ImageQuotaOptions.WarnPercent) return;
        seller.AiQuotaWarnedAt = _clock.GetUtcNow().UtcDateTime;
        await _sender.SendTextMessageAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get("usage.008", limit, Math.Min(seller.AiUnitsUsed, limit), Math.Max(0, limit - seller.AiUnitsUsed)), ct);
    }

    /// <summary>Text reply when the quota is used up: what still works without units, and how to upgrade.</summary>
    private string AiQuotaGuideText(Seller seller) =>
        MessageTemplates.Get("usage.010", AiQuotaLimit(seller), NextQuotaMonth());

    /// <summary>Voice reply when the quota is used up: the voice note is not read.</summary>
    private string AiQuotaVoiceBlockedText(Seller seller) =>
        MessageTemplates.Get("usage.009", AiQuotaLimit(seller), NextQuotaMonth());

    private string NextQuotaMonth() =>
        SellerClock.ToLocal(null, SellerClock.CurrentMonthRangeUtc(null, _clock.GetUtcNow().UtcDateTime).EndUtc)
            .ToString("d MMMM", System.Globalization.CultureInfo.InvariantCulture);
}

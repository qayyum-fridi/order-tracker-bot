using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Application.Time;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// Section "AiQuotas": AI units a seller may use per Pakistan-time calendar month, by plan. 0 = unlimited.
/// Typed commands, buttons, list taps and bare YES / NO / numbers cost nothing. An AI-read text costs 1 unit; a voice note costs 2 units
/// (its transcript and its reading), taken before the download. A call that gives no answer (HTTP error, timeout, exception, no key) is given back.
/// </summary>
public sealed class AiQuotaOptions
{
    public const string SectionName = "AiQuotas";

    public int Trial { get; set; } = 150;
    public int Basic { get; set; } = 250;
    public int Pro { get; set; } = 600;
    /// <summary>Sellers who are not billed (the free tier, or billing off).</summary>
    public int Free { get; set; } = 3000;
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
    /// <summary>True once a paid reading of the current message has answered: its unit is used, whatever a later call does.</summary>
    private bool _aiTextAnsweredThisTurn;
    /// <summary>True when this message's unit was given back after a failed call. A second reader of the same message takes it again without being refused.</summary>
    private bool _aiTextReturnedThisTurn;
    /// <summary>True from taking a voice note's units until its transcript is read: a note that fails before that costs nothing.</summary>
    private bool _voiceUnitsOpen;

    /// <summary>Starts the unit bookkeeping of one message; <paramref name="charged"/> when its unit is already taken (a voice note).</summary>
    private void ResetAiTextUnit(bool charged = false)
    {
        _aiTextChargedThisTurn = charged;
        _aiTextAnsweredThisTurn = false;
        _aiTextReturnedThisTurn = false;
    }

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
        if (_aiQuota is null || _aiTextChargedThisTurn || _aiTextReturnedThisTurn) return true;
        if (!await TakeAiUnitsAsync(seller, TextReadUnits, ct)) return false;
        _aiTextChargedThisTurn = true;
        return true;
    }

    /// <summary>
    /// One AI reading of the current message. A call that throws or gives no answer (<paramref name="answered"/> is false) hands the message's unit back,
    /// so an outage never uses up a seller's month; the next reader of the same message takes the unit again.
    /// </summary>
    private async Task<T> MeteredReadAsync<T>(Seller? seller, Func<Task<T>> call, Func<T, bool> answered)
    {
        if (_aiQuota is null || seller is null) return await call();
        if (_aiTextReturnedThisTurn)
        {
            seller.AiUnitsUsed += TextReadUnits;
            _aiTextReturnedThisTurn = false;
            _aiTextChargedThisTurn = true;
        }
        var ok = false;
        try
        {
            var result = await call();
            ok = answered(result);
            return result;
        }
        finally
        {
            if (ok) _aiTextAnsweredThisTurn = true;
            else if (_aiTextChargedThisTurn && !_aiTextAnsweredThisTurn)
            {
                seller.AiUnitsUsed = Math.Max(0, seller.AiUnitsUsed - TextReadUnits);
                _aiTextChargedThisTurn = false;
                _aiTextReturnedThisTurn = true;
            }
        }
    }

    /// <summary>Gives a voice note's units back when the note was never read (too short or long, a repeat, no download, a failed transcript, a timeout).</summary>
    private void GiveBackVoiceAiUnits(Seller seller)
    {
        _voiceUnitsOpen = false;
        if (_aiQuota is null) return;
        seller.AiUnitsUsed = Math.Max(0, seller.AiUnitsUsed - VoiceAiUnits);
    }

    /// <summary>Sent once a month, when 80% of the AI quota is used. Sent on its own, never in place of an answer.</summary>
    private async Task WarnAiQuotaAsync(Seller seller, int limit, CancellationToken ct)
    {
        if (limit <= 0 || seller.AiQuotaWarnedAt is not null || seller.AiUnitsUsed * 100 < limit * ImageQuotaOptions.WarnPercent) return;
        seller.AiQuotaWarnedAt = _clock.GetUtcNow().UtcDateTime;
        await _sender.SendTextMessageAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get(CanUpgradeQuota(seller) ? "usage.008" : "usage.011", limit, Math.Min(seller.AiUnitsUsed, limit), Math.Max(0, limit - seller.AiUnitsUsed)), ct);
    }

    /// <summary>Only a billed seller below Pro can buy more. A free seller told to subscribe would only hear that the account is free.</summary>
    private bool CanUpgradeQuota(Seller seller) => BillingApplies(seller) && seller.Plan != SubscriptionPlan.Pro;

    /// <summary>Text reply when the quota is used up: what still works without units, and how to get more (subscribe, or support when there is nothing to buy).</summary>
    private string AiQuotaGuideText(Seller seller) =>
        MessageTemplates.Get(CanUpgradeQuota(seller) ? "usage.010" : "usage.013", AiQuotaLimit(seller), NextQuotaMonth());

    /// <summary>Voice reply when the quota is used up: the voice note is not read.</summary>
    private string AiQuotaVoiceBlockedText(Seller seller) =>
        MessageTemplates.Get(CanUpgradeQuota(seller) ? "usage.009" : "usage.012", AiQuotaLimit(seller), NextQuotaMonth());

    private string NextQuotaMonth() =>
        SellerClock.ToLocal(null, SellerClock.CurrentMonthRangeUtc(null, _clock.GetUtcNow().UtcDateTime).EndUtc)
            .ToString("d MMMM", System.Globalization.CultureInfo.InvariantCulture);
}

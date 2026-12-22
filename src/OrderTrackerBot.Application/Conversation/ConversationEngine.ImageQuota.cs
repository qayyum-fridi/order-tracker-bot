using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Application.Time;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// Section "ImageQuotas": pictures a seller may send per Pakistan-time calendar month, by plan. 0 = unlimited.
/// A picture is 1 unit; one that needs a price-list or register read (the dearer second read) is <see cref="HeavyReadUnits"/> in total.
/// </summary>
public sealed class ImageQuotaOptions
{
    public const string SectionName = "ImageQuotas";
    /// <summary>Total units of a picture that needed a price-list or register read (1 at arrival, the rest when that read runs).</summary>
    public const int HeavyReadUnits = 3;
    /// <summary>The seller is warned once a month when this share of the quota is used.</summary>
    public const int WarnPercent = 80;

    public int Trial { get; set; } = 20;
    public int Basic { get; set; } = 30;
    public int Pro { get; set; } = 80;
    /// <summary>Sellers who are not billed (the free tier, or billing off).</summary>
    public int Free { get; set; } = 300;
}

// Monthly picture quota. Checked in the same place as the hourly cap, before the picture is downloaded, so a refused picture costs nothing.
// Text and voice are never refused by it. No quota object means no limit (the unit tests that do not set one keep the plain behaviour).
public partial class ConversationEngine
{
    private readonly ImageQuotaOptions? _imageQuota;

    /// <summary>The picture being handled, and the session data that remembers what was charged for it (set where a picture enters).</summary>
    private string? _quotaMediaId;
    private SessionContextData? _quotaCtx;

    private const string HeavySuffix = "#heavy";
    private const int MaxChargedImageIds = 60;

    private int ImageQuotaLimit(Seller seller)
    {
        var quota = _imageQuota!;
        if (!BillingApplies(seller)) return quota.Free;
        return seller.Plan switch
        {
            SubscriptionPlan.Pro => quota.Pro,
            SubscriptionPlan.Basic => quota.Basic,
            SubscriptionPlan.Free => quota.Free,
            _ => quota.Trial
        };
    }

    /// <summary>Starts new counts (pictures and AI units) when the Pakistan-time month has changed since the last use.</summary>
    private void RollImagePeriod(Seller seller)
    {
        var monthStart = SellerClock.CurrentMonthRangeUtc(null, _clock.GetUtcNow().UtcDateTime).StartUtc;
        if (seller.ImagePeriodStart == monthStart) return;
        seller.ImagePeriodStart = monthStart;
        seller.ImagesUsed = 0;
        seller.ImageQuotaWarnedAt = null;
        seller.AiUnitsUsed = 0;
        seller.AiQuotaWarnedAt = null;
    }

    private static void Remember(SessionContextData ctx, string key)
    {
        var list = ctx.ChargedImageIds ??= new List<string>();
        list.Add(key);
        if (list.Count > MaxChargedImageIds) ctx.ChargedImageIds = list.TakeLast(MaxChargedImageIds).ToList();
    }

    /// <summary>
    /// Takes the picture's first unit. True when it may go on: it fits the quota, was already charged (a tap on the same picture), or no quota is set.
    /// <paramref name="charged"/> is true only when this call took the unit, so the caller knows what to give back.
    /// When refused, <paramref name="refusal"/> is the message for the seller.
    /// </summary>
    private bool TryTakeImageQuota(Seller seller, SessionContextData ctx, string mediaId, out bool charged, out string? refusal)
    {
        charged = false;
        refusal = null;
        if (_imageQuota is null) return true;
        RollImagePeriod(seller);
        if (ctx.ChargedImageIds?.Contains(mediaId) == true) return true;
        var limit = ImageQuotaLimit(seller);
        if (limit > 0 && seller.ImagesUsed >= limit)
        {
            refusal = ImageQuotaReachedText(seller, limit);
            return false;
        }
        seller.ImagesUsed += 1;
        Remember(ctx, mediaId);
        charged = true;
        return true;
    }

    /// <summary>Gives the first unit back: the picture ended without any paid read (download failed, a question, not supported).</summary>
    private void RefundImageQuota(Seller seller, SessionContextData ctx, string mediaId)
    {
        if (_imageQuota is null || ctx.ChargedImageIds is not { } list || !list.Remove(mediaId)) return;
        seller.ImagesUsed = Math.Max(0, seller.ImagesUsed - 1);
    }

    /// <summary>
    /// A price-list or register read is about to run for the current picture: the extra units are taken, once per picture
    /// (a tap on the same picture never charges again). The read runs even when this passes the limit: the picture was let in, and the next one is refused.
    /// </summary>
    private async Task ChargeHeavyReadAsync(Seller seller, CancellationToken ct)
    {
        if (_imageQuota is null || _quotaMediaId is null || _quotaCtx is null) return;
        var key = _quotaMediaId + HeavySuffix;
        if (_quotaCtx.ChargedImageIds?.Contains(key) == true) return;
        RollImagePeriod(seller);
        seller.ImagesUsed += ImageQuotaOptions.HeavyReadUnits - 1;
        Remember(_quotaCtx, key);
        await WarnImageQuotaAsync(seller, ct);
    }

    /// <summary>Gives the extra units of the current picture back: the price-list or register read gave no answer.</summary>
    private void RefundHeavyRead(Seller seller)
    {
        if (_imageQuota is null || _quotaMediaId is null || _quotaCtx?.ChargedImageIds?.Remove(_quotaMediaId + HeavySuffix) != true) return;
        seller.ImagesUsed = Math.Max(0, seller.ImagesUsed - (ImageQuotaOptions.HeavyReadUnits - 1));
    }

    /// <summary>The AI gave no answer for the current picture: nothing it cost stays charged.</summary>
    private void RefundUnreadPicture(Seller seller)
    {
        RefundHeavyRead(seller);
        if (_quotaMediaId is not null && _quotaCtx is not null) RefundImageQuota(seller, _quotaCtx, _quotaMediaId);
    }

    /// <summary>The price-list / menu read on the stronger model: the extra units are taken first, then the read runs.</summary>
    private async Task<Ai.AiPictureReading?> ReadPriceListAsync(Seller seller, Ai.AiImageInput image, CancellationToken ct)
    {
        await ChargeHeavyReadAsync(seller, ct);
        var reading = await _ai.ReadPictureAsync(PictureLabels.Products, image, ct);
        if (reading is null) RefundHeavyRead(seller);
        return reading;
    }

    /// <summary>Sent once a month, when 80% of the quota is used. Sent on its own so it never replaces the answer to the picture.</summary>
    private async Task WarnImageQuotaAsync(Seller seller, CancellationToken ct)
    {
        if (_imageQuota is null) return;
        var limit = ImageQuotaLimit(seller);
        if (limit <= 0 || seller.ImageQuotaWarnedAt is not null || seller.ImagesUsed * 100 < limit * ImageQuotaOptions.WarnPercent) return;
        seller.ImageQuotaWarnedAt = _clock.GetUtcNow().UtcDateTime;
        await _sender.SendTextMessageAsync(seller.WhatsAppPhoneNumber,
            MessageTemplates.Get(CanUpgradeQuota(seller) ? "usage.005" : "usage.014", limit, Math.Min(seller.ImagesUsed, limit), Math.Max(0, limit - seller.ImagesUsed)), ct);
    }

    private string ImageQuotaReachedText(Seller seller, int limit)
    {
        var nextMonth = SellerClock.ToLocal(null, SellerClock.CurrentMonthRangeUtc(null, _clock.GetUtcNow().UtcDateTime).EndUtc)
            .ToString("d MMMM", System.Globalization.CultureInfo.InvariantCulture);
        // A seller who can still upgrade is told how; Pro and unbilled sellers are pointed to support.
        return CanUpgradeQuota(seller)
            ? MessageTemplates.Get("usage.006", limit, $"{_billing.ProPrice:0}", nextMonth)
            : MessageTemplates.Get("usage.007", limit, nextMonth);
    }
}

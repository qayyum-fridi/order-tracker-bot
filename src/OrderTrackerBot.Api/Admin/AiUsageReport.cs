using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Infrastructure.Persistence;

namespace OrderTrackerBot.Api.Admin;

/// <summary>p50 / p95 of a measure (nearest rank). Null when there were no values.</summary>
public sealed record PercentilesDto(double? P50, double? P95);

/// <summary>
/// AI use of one model or one seller. <see cref="UnpricedCalls"/> answered but have no cost: no usage in the answer (speech), or no
/// configured rate for the model. <see cref="EstimatedUsd"/> sums the priced calls only, so it is a lower bound when UnpricedCalls &gt; 0.
/// </summary>
public sealed record AiUsageGroupDto(
    string Key, int Calls, int FailedCalls, long PromptTokens, long CompletionTokens, decimal EstimatedUsd, int UnpricedCalls);

public sealed record AiUsageReportDto(
    int Days,
    int Messages,
    PercentilesDto MessageMs,
    IReadOnlyDictionary<string, int> Outcomes,
    int AiCalls,
    int FailedAiCalls,
    PercentilesDto AiCallMs,
    PercentilesDto AiMsPerMessage,
    PercentilesDto UsdPerMessage,
    decimal EstimatedUsd,
    int UnpricedCalls,
    IReadOnlyList<AiUsageGroupDto> ByModel,
    IReadOnlyList<AiUsageGroupDto> BySeller,
    string Note);

/// <summary>Latency and AI cost from PipelineTraces (one row per message) and AiCallLogs (one row per AI HTTP attempt).</summary>
public static class AiUsageReport
{
    private const int TopSellers = 20;

    public static async Task<AiUsageReportDto> BuildAsync(AppDbContext db, int days, DateTime nowUtc, CancellationToken ct)
    {
        var from = nowUtc.AddDays(-days);
        var messages = await db.PipelineTraces.AsNoTracking().Where(t => t.CreatedAt >= from)
            .Select(t => new { t.TotalMs, t.Outcome }).ToListAsync(ct);
        var calls = await db.AiCallLogs.AsNoTracking().Where(c => c.CreatedAt >= from).ToListAsync(ct);

        var perMessage = calls.GroupBy(c => c.TraceId).Select(g => new
        {
            Ms = g.Sum(c => c.Ms),
            // A message with any unpriced answered call has no known total, so it is left out of the per-message cost percentiles.
            Usd = g.Any(c => IsOk(c.StatusCode) && c.EstimatedUsd is null) ? (decimal?)null : g.Sum(c => c.EstimatedUsd ?? 0m),
        }).ToList();

        return new AiUsageReportDto(
            days,
            messages.Count,
            Percentiles(messages.Select(m => (double)m.TotalMs)),
            messages.GroupBy(m => m.Outcome).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            calls.Count,
            calls.Count(c => !IsOk(c.StatusCode)),
            Percentiles(calls.Select(c => (double)c.Ms)),
            Percentiles(perMessage.Select(m => (double)m.Ms)),
            Percentiles(perMessage.Where(m => m.Usd is not null).Select(m => (double)m.Usd!.Value)),
            calls.Sum(c => c.EstimatedUsd ?? 0m),
            calls.Count(c => IsOk(c.StatusCode) && c.EstimatedUsd is null),
            Group(calls, c => c.Model ?? "(unknown)").OrderByDescending(g => g.EstimatedUsd).ThenBy(g => g.Key, StringComparer.Ordinal).ToList(),
            Group(calls, c => c.SellerId?.ToString() ?? "(none)").OrderByDescending(g => g.EstimatedUsd).ThenByDescending(g => g.Calls)
                .Take(TopSellers).ToList(),
            "Cost is estimated from reported tokens × OpenAi:Prices, not billed amounts. Unpriced calls (speech output, models without a rate) " +
            "are counted but not costed. Only AI calls made while handling a WhatsApp message are logged; rows are kept 90 days.");
    }

    /// <summary>Nearest-rank percentile: the smallest value with at least p% of values at or below it.</summary>
    public static PercentilesDto Percentiles(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0) return new PercentilesDto(null, null);
        double At(double p) => sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Count) - 1)];
        return new PercentilesDto(At(0.50), At(0.95));
    }

    private static bool IsOk(int status) => status is >= 200 and < 300;

    private static IEnumerable<AiUsageGroupDto> Group(
        IEnumerable<Domain.Entities.AiCallLog> calls, Func<Domain.Entities.AiCallLog, string> key) =>
        calls.GroupBy(key).Select(g => new AiUsageGroupDto(
            g.Key,
            g.Count(),
            g.Count(c => !IsOk(c.StatusCode)),
            g.Sum(c => (long)(c.PromptTokens ?? 0)),
            g.Sum(c => (long)(c.CompletionTokens ?? 0)),
            g.Sum(c => c.EstimatedUsd ?? 0m),
            g.Count(c => IsOk(c.StatusCode) && c.EstimatedUsd is null)));
}

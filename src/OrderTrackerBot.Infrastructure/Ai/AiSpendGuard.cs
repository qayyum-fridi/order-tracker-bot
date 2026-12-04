using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderTrackerBot.Application.Abstractions;

namespace OrderTrackerBot.Infrastructure.Ai;

/// <summary>
/// Caps what all sellers together can spend on AI (<see cref="OpenAiOptions.ShopUsdPerHour"/> / <see cref="OpenAiOptions.ShopUsdPerDay"/>),
/// on top of the per-seller limits. Spend is kept in memory and read back from AiCallLogs after a restart, so restarting does not reset it.
/// Amounts are estimates. Calls already in flight can take it slightly past a cap. In-process: each app instance counts its own calls.
/// </summary>
public sealed class AiSpendGuard
{
    private const decimal NearShare = 0.8m;
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    private readonly OpenAiOptions _options;
    private readonly IServiceScopeFactory _scopes;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<(DateTime At, decimal Usd)> _spent = new();
    private readonly Dictionary<IssueCode, DateTime> _told = new();
    private bool _loaded;

    public AiSpendGuard(IOptions<OpenAiOptions> options, IServiceScopeFactory scopes)
    {
        _options = options.Value;
        _scopes = scopes;
    }

    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    private bool Capped => _options.ShopUsdPerHour > 0 || _options.ShopUsdPerDay > 0;

    /// <summary>False while either cap is used up.</summary>
    public async Task<bool> AllowAsync(CancellationToken ct = default)
    {
        if (!Capped) return true;
        await _gate.WaitAsync(ct);
        try
        {
            await LoadAsync(ct);
            return UsedShare() < 1;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Counts one paid call; null = it could not be priced. Tells the founder when a cap is near or reached, at most hourly.</summary>
    public async Task RecordAsync(decimal? usd)
    {
        if (!Capped) return;
        IssueCode? alert = null;
        var detail = "";
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            await LoadAsync(CancellationToken.None);
            var now = UtcNow();
            _spent.Add((now, usd ?? _options.UnpricedCallUsd));
            var share = UsedShare();
            var code = share >= 1 ? IssueCodes.AiSpendCapReached : share >= NearShare ? IssueCodes.AiSpendNearCap : null;
            if (code is not null && (!_told.TryGetValue(code, out var last) || now - last >= Hour))
            {
                _told[code] = now;
                alert = code;
                detail = $"Estimated USD {Sum(Hour):0.00} of {_options.ShopUsdPerHour:0.00} in the last hour, {Sum(Day):0.00} of {_options.ShopUsdPerDay:0.00} in 24 hours (0 = no cap).";
            }
        }
        finally { _gate.Release(); }

        if (alert is null) return;
        using var scope = _scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IIssueReporter>().ReportAsync(alert, null, detail, null, CancellationToken.None);
    }

    private decimal Sum(TimeSpan window)
    {
        var from = UtcNow() - window;
        return _spent.Where(s => s.At > from).Sum(s => s.Usd);
    }

    /// <summary>The fuller of the two caps: 1 or more means used up.</summary>
    private decimal UsedShare()
    {
        var from = UtcNow() - Day;
        _spent.RemoveAll(s => s.At <= from);
        var hour = _options.ShopUsdPerHour > 0 ? Sum(Hour) / _options.ShopUsdPerHour : 0;
        var day = _options.ShopUsdPerDay > 0 ? Sum(Day) / _options.ShopUsdPerDay : 0;
        return Math.Max(hour, day);
    }

    // Once per process: the last day's successful calls. A database that cannot be read must not stop the bot; it is tried again next call.
    private async Task LoadAsync(CancellationToken ct)
    {
        if (_loaded) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
            var from = UtcNow() - Day;
            var rows = await db.AiCallLogs.AsNoTracking()
                .Where(c => c.CreatedAt > from && c.StatusCode >= 200 && c.StatusCode < 300)
                .Select(c => new { c.CreatedAt, c.EstimatedUsd })
                .ToListAsync(ct);
            _spent.AddRange(rows.Select(r => (r.CreatedAt, r.EstimatedUsd ?? _options.UnpricedCallUsd)));
            _loaded = true;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
    }
}

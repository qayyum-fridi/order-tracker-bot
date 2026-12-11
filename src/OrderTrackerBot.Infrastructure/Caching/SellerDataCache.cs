using Microsoft.Extensions.Caching.Memory;
using OrderTrackerBot.Application.Abstractions;

namespace OrderTrackerBot.Infrastructure.Caching;

/// <summary>
/// <see cref="ISellerDataCache"/> on <see cref="IMemoryCache"/>. Each seller has a generation token; cache keys include it, so
/// invalidating is one write and old entries simply expire. A load that started before an invalidation stores its result under the
/// old generation, which nothing reads again, so a stale value can never be served after a write.
/// </summary>
public sealed class SellerDataCache : ISellerDataCache
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly IMemoryCache _cache;

    public SellerDataCache(IMemoryCache cache) => _cache = cache;

    private static string GenerationKey(int sellerId) => $"seller:{sellerId}:generation";

    private string Generation(int sellerId) =>
        _cache.GetOrCreate(GenerationKey(sellerId), e => { e.Priority = CacheItemPriority.High; e.SlidingExpiration = TimeSpan.FromHours(6); return Guid.NewGuid().ToString("N"); })!;

    public async Task<T> GetOrCreateAsync<T>(int sellerId, string key, Func<Task<T>> load) where T : class
    {
        var cacheKey = $"seller:{sellerId}:{Generation(sellerId)}:{key}";
        if (_cache.TryGetValue(cacheKey, out T? cached) && cached is not null) return cached;

        var value = await load();
        _cache.Set(cacheKey, value, new MemoryCacheEntryOptions { SlidingExpiration = Lifetime });
        return value;
    }

    public void Invalidate(int sellerId) => _cache.Set(GenerationKey(sellerId), Guid.NewGuid().ToString("N"), new MemoryCacheEntryOptions
    {
        Priority = CacheItemPriority.High,
        SlidingExpiration = TimeSpan.FromHours(6)
    });
}

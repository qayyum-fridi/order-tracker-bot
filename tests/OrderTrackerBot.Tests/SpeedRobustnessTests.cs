using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Infrastructure.Caching;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>Phase 3 speed and robustness: the LLM bypass for deterministic input, and the per-seller cache with its write-path invalidation.</summary>
public class SpeedRobustnessTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly SellerDataCache _cache = new(new MemoryCache(new MemoryCacheOptions()));

    public SpeedRobustnessTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    private AppDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        var db = new AppDbContext(options, _cache);
        db.Database.EnsureCreated();
        return db;
    }

    [Theory]
    [InlineData("1200")]
    [InlineData("Rs 1,200")]
    [InlineData("menu")]
    [InlineData("orders today")]
    [InlineData("aaj ka hisaab")]
    [InlineData("low stock")]
    [InlineData("udhaar list")]
    public void Deterministic_typed_input_skips_the_understanding_call(string message)
    {
        Assert.True(ConversationEngine.SkipsModelFirst(message));
    }

    [Theory]
    [InlineData("Ali ko 2 jora bhejo")]
    [InlineData("1200 ka order Ali ka")]
    public void Sentences_still_go_to_the_understanding_call(string message)
    {
        Assert.False(ConversationEngine.SkipsModelFirst(message));
    }

    [Fact]
    public void A_bare_amount_spoken_in_a_voice_note_still_goes_to_the_understanding_call()
    {
        Assert.False(ConversationEngine.SkipsModelFirst("1200", fromVoice: true));
    }

    [Fact]
    public async Task Seller_cache_loads_once_until_invalidated_and_keeps_sellers_apart()
    {
        var loads = 0;
        Task<string> Load() { loads++; return Task.FromResult("v" + loads); }

        Assert.Equal("v1", await _cache.GetOrCreateAsync(1, "customers", Load));
        Assert.Equal("v1", await _cache.GetOrCreateAsync(1, "customers", Load));
        Assert.Equal("other", await _cache.GetOrCreateAsync(2, "customers", () => Task.FromResult("other")));
        Assert.Equal(1, loads);

        _cache.Invalidate(1);
        Assert.Equal("v2", await _cache.GetOrCreateAsync(1, "customers", Load));
    }

    [Fact]
    public async Task Saving_a_customer_invalidates_only_that_sellers_cached_data()
    {
        var loads = new Dictionary<int, int>();
        Task<string> Loader(int seller) { loads[seller] = loads.GetValueOrDefault(seller) + 1; return Task.FromResult($"seller {seller} #{loads[seller]}"); }

        await _cache.GetOrCreateAsync(7, "customers", () => Loader(7));
        await _cache.GetOrCreateAsync(8, "customers", () => Loader(8));

        using (var db = NewContext())
        {
            db.Sellers.Add(new Seller { Id = 7, WhatsAppPhoneNumber = "923000000007" });
            db.Sellers.Add(new Seller { Id = 8, WhatsAppPhoneNumber = "923000000008" });
            await db.SaveChangesAsync();
            db.Customers.Add(new Customer { SellerId = 7, Name = "Sara" });
            await db.SaveChangesAsync();
        }

        Assert.Equal("seller 7 #2", await _cache.GetOrCreateAsync(7, "customers", () => Loader(7)));
        Assert.Equal("seller 8 #1", await _cache.GetOrCreateAsync(8, "customers", () => Loader(8)));
    }

    [Fact]
    public async Task A_save_that_changes_nothing_keeps_the_cache()
    {
        var loads = 0;
        Task<string> Load() { loads++; return Task.FromResult("x"); }
        await _cache.GetOrCreateAsync(3, "customers", Load);

        using (var db = NewContext())
        {
            await db.SaveChangesAsync();
        }

        await _cache.GetOrCreateAsync(3, "customers", Load);
        Assert.Equal(1, loads);
    }
}

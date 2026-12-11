namespace OrderTrackerBot.Application.Abstractions;

/// <summary>
/// Read-only per-seller data kept in memory between messages (customer names, chat-facing snapshots). Values are copies that
/// hold no tracked entities. Anything that writes a seller's customers or orders calls <see cref="Invalidate"/> (AppDbContext does it
/// on SaveChanges), so the next read loads fresh data.
/// </summary>
public interface ISellerDataCache
{
    Task<T> GetOrCreateAsync<T>(int sellerId, string key, Func<Task<T>> load) where T : class;

    /// <summary>Drops everything cached for this seller. Entries are not removed one by one: the seller's generation moves on.</summary>
    void Invalidate(int sellerId);
}

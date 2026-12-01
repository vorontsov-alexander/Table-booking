using System.Text.Json;
using StackExchange.Redis;

namespace TableBooking.Booking;

internal sealed class TableCatalog(IConnectionMultiplexer redis, BookingStore store, ILogger<TableCatalog> logger)
{
    private const string Key = "booking:tables:v1";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);

    public async Task<(RestaurantTable[] Tables, bool CacheHit)> Get(CancellationToken ct)
    {
        var cache = redis.GetDatabase();
        try
        {
            var value = await cache.StringGetAsync(Key).WaitAsync(ct);
            if (value.HasValue && JsonSerializer.Deserialize<RestaurantTable[]>(value.ToString()) is { } cached)
                return (cached, true);
        }
        catch (Exception exception) when (exception is RedisException or RedisTimeoutException or JsonException)
        {
            logger.LogWarning(exception, "Table cache read failed.");
        }

        var tables = await store.GetTables(ct);
        try
        {
            await cache.StringSetAsync(Key, JsonSerializer.Serialize(tables), CacheDuration).WaitAsync(ct);
        }
        catch (Exception exception) when (exception is RedisException or RedisTimeoutException)
        {
            logger.LogWarning(exception, "Table cache write failed.");
        }

        return (tables, false);
    }
}

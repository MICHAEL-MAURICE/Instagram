using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Instagram.BuildingBlocks.Messaging;

/// <summary>Inbox entries in Redis with a 7 day TTL. If Redis is unavailable the inbox degrades to
/// "not processed" and correctness falls back to handler idempotency.</summary>
public sealed class RedisInboxStore(IConnectionMultiplexer redis, ILogger<RedisInboxStore> logger) : IInboxStore
{
    private static readonly TimeSpan Ttl = TimeSpan.FromDays(7);

    public async Task<bool> HasProcessedAsync(string consumer, Guid messageId, CancellationToken ct)
    {
        try { return await redis.GetDatabase().KeyExistsAsync($"inbox:{consumer}:{messageId:N}"); }
        catch (Exception ex) when (Instagram.BuildingBlocks.Caching.RedisCircuit.IsCacheFailure(ex))
        {
            logger.LogDebug(ex, "Inbox check unavailable");
            return false;
        }
    }

    public async Task MarkProcessedAsync(string consumer, Guid messageId, CancellationToken ct)
    {
        try { await redis.GetDatabase().StringSetAsync($"inbox:{consumer}:{messageId:N}", "1", Ttl); }
        catch (Exception ex) when (Instagram.BuildingBlocks.Caching.RedisCircuit.IsCacheFailure(ex)) { logger.LogDebug(ex, "Inbox mark unavailable"); }
    }
}

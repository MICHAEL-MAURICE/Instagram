using System.Text.Json;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Instagram.BuildingBlocks.Caching;

/// <summary>
/// Two-level cache-aside: L1 = bounded IMemoryCache per instance, L2 = Redis shared across instances.
/// Features: request coalescing (stampede protection), TTL jitter, negative caching, Redis circuit
/// breaker (safe during outages), cross-instance L1 invalidation via Redis pub/sub, hit/miss metrics.
/// L1 also absorbs hot keys: a celebrity post read 100k times/s is served from process memory.
/// </summary>
public sealed class TieredCache
{
    public const string InvalidationChannel = "cache:invalidate";
    private static readonly byte[] NegativeMarker = "\u0000null"u8.ToArray();
    private readonly IMemoryCache _l1;
    private readonly RedisCircuit _redis;
    private readonly SingleFlight _flight = new();
    private readonly ILogger<TieredCache> _logger;

    public TieredCache(IMemoryCache l1, RedisCircuit redis, ILogger<TieredCache> logger)
    {
        _l1 = l1; _redis = redis; _logger = logger;
        try
        {
            redis.Multiplexer.GetSubscriber().Subscribe(RedisChannel.Literal(InvalidationChannel), (_, key) =>
            {
                if (!key.IsNullOrEmpty) _l1.Remove(key.ToString());
            });
        }
        catch (Exception ex) { logger.LogWarning(ex, "Could not subscribe to cache invalidation channel"); }
    }

    public RedisCircuit Redis => _redis;

    public async Task<T?> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T?>> factory, CachePolicy policy, CancellationToken ct = default)
        where T : class
    {
        if (policy.UseL1 && _l1.TryGetValue(key, out var cached))
        {
            Hit("l1");
            return cached as T; // NegativeEntry => null
        }

        return await _flight.RunAsync(key, async () =>
        {
            if (policy.UseL2)
            {
                var raw = await _redis.TryAsync(db => db.StringGetAsync(key));
                if (raw.HasValue)
                {
                    Hit("l2");
                    var bytes = (byte[])raw!;
                    if (bytes.AsSpan().SequenceEqual(NegativeMarker)) { SetL1(key, NegativeEntry.Instance, policy, negative: true); return null; }
                    var value = JsonSerializer.Deserialize<T>(bytes, EventSerializer.Options);
                    if (value is not null) SetL1(key, value, policy);
                    return value;
                }
            }

            Telemetry.CacheMisses.Add(1, new KeyValuePair<string, object?>("cache", Prefix(key)));
            var created = await factory(ct);
            if (created is null)
            {
                if (policy.NegativeTtl is { } neg)
                {
                    SetL1(key, NegativeEntry.Instance, policy, negative: true);
                    if (policy.UseL2) await _redis.TryAsync(db => db.StringSetAsync(key, NegativeMarker, Ttl.WithJitter(neg, policy.Jitter)));
                }
                return null;
            }
            SetL1(key, created, policy);
            if (policy.UseL2)
                await _redis.TryAsync(db => db.StringSetAsync(key, JsonSerializer.SerializeToUtf8Bytes(created, EventSerializer.Options), Ttl.WithJitter(policy.L2Ttl, policy.Jitter)));
            return created;
        }, () => Telemetry.CacheCoalesced.Add(1));
    }

    /// <summary>Remove from L1 here, from Redis, and broadcast so other instances drop their L1 copy.</summary>
    public async Task InvalidateAsync(string key)
    {
        _l1.Remove(key);
        await _redis.TryAsync(async db =>
        {
            await db.KeyDeleteAsync(key);
            await _redis.Multiplexer.GetSubscriber().PublishAsync(RedisChannel.Literal(InvalidationChannel), key);
            return true;
        });
    }

    public void InvalidateLocal(string key) => _l1.Remove(key);

    private void SetL1(string key, object value, CachePolicy policy, bool negative = false)
    {
        if (!policy.UseL1) return;
        var ttl = negative && policy.NegativeTtl is { } n ? (n < policy.L1Ttl ? n : policy.L1Ttl) : policy.L1Ttl;
        _l1.Set(key, value, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Ttl.WithJitter(ttl, policy.Jitter), Size = 1 });
    }

    private static void Hit(string layer) => Telemetry.CacheHits.Add(1, new KeyValuePair<string, object?>("layer", layer));
    private static string Prefix(string key) { var i = key.IndexOf(':'); return i > 0 ? key[..i] : key; }

    private sealed class NegativeEntry { public static readonly NegativeEntry Instance = new(); }
}

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Instagram.BuildingBlocks.Caching;

/// <summary>
/// Tracks Redis health. After N consecutive failures the circuit opens and every caller skips
/// Redis immediately (no 1s timeouts per request) until a half-open probe succeeds. This is what
/// keeps feed latency bounded during a Redis outage (scenario 11): the system falls back to
/// Cassandra + L1 instead of stalling on cache calls.
/// </summary>
public sealed class RedisCircuit(IConnectionMultiplexer redis, IOptions<RedisOptions> options, ILogger<RedisCircuit> logger)
{
    private int _failures;
    private long _openUntilTicks;
    public IConnectionMultiplexer Multiplexer => redis;

    public bool IsAvailable
    {
        get
        {
            var until = Interlocked.Read(ref _openUntilTicks);
            if (until == 0) return redis.IsConnected || _failures < options.Value.FailureThreshold;
            // half-open: allow traffic once the open window has elapsed and the multiplexer reconnected
            return DateTime.UtcNow.Ticks > until && redis.IsConnected;
        }
    }

    public string State => Interlocked.Read(ref _openUntilTicks) == 0 ? "closed" : IsAvailable ? "half-open" : "open";

    public void Success()
    {
        if (Interlocked.Exchange(ref _failures, 0) >= options.Value.FailureThreshold)
            logger.LogInformation("Redis circuit closed");
        Interlocked.Exchange(ref _openUntilTicks, 0);
    }

    public void Failure(Exception ex)
    {
        var n = Interlocked.Increment(ref _failures);
        Hosting.Telemetry.CacheErrors.Add(1);
        if (n >= options.Value.FailureThreshold)
        {
            Interlocked.Exchange(ref _openUntilTicks, DateTime.UtcNow.AddSeconds(options.Value.OpenSeconds).Ticks);
            if (n == options.Value.FailureThreshold)
                logger.LogWarning(ex, "Redis circuit opened after {Failures} failures", n);
        }
    }

    public async Task<T?> TryAsync<T>(Func<IDatabase, Task<T>> op, T? fallback = default)
    {
        if (!IsAvailable) return fallback;
        try
        {
            var r = await op(redis.GetDatabase());
            Success();
            return r;
        }
        // OperationCanceledException: callers pass no token, so a cancellation here comes from the multiplexer itself, which
        // cancels its queued commands when it declares a connection dead. Found in S11: 50 requests failed with 500 at that
        // moment before this was caught.
        catch (Exception ex) when (ex is RedisException or TimeoutException or ObjectDisposedException or OperationCanceledException)
        {
            Failure(ex);
            return fallback;
        }
    }
}

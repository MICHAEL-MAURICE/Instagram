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

    /// <summary>True for any exception except ones the process cannot recover from.</summary>
    public static bool IsCacheFailure(Exception ex) => ex is not (OutOfMemoryException or InsufficientExecutionStackException);

    public async Task<T?> TryAsync<T>(Func<IDatabase, Task<T>> op, T? fallback = default)
    {
        if (!IsAvailable) return fallback;
        try
        {
            var r = await op(redis.GetDatabase());
            Success();
            return r;
        }
        // Every exception from a cache operation is a cache failure: the request falls back instead of failing. S11 found two
        // exception types escaping the earlier RedisException/TimeoutException filter at the moment the multiplexer declares a
        // hung connection dead: TaskCanceledException (queued commands cancelled) and InvalidOperationException (pipe reader
        // completed). Each turned a cache miss into an HTTP 500. Failures count toward opening the circuit and are logged when it opens, so a non-Redis bug in an op still
        // shows up (cache-error metric, "Redis circuit opened" warning with the exception).
        catch (Exception ex) when (IsCacheFailure(ex))
        {
            Failure(ex);
            return fallback;
        }
    }
}

namespace Instagram.BuildingBlocks.Caching;

public sealed record CachePolicy
{
    /// <summary>In-process TTL. Short: L1 copies are invalidated best-effort via pub/sub.</summary>
    public TimeSpan L1Ttl { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan L2Ttl { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Random +/- fraction applied to TTLs so keys written together do not expire together.</summary>
    public double Jitter { get; init; } = 0.2;
    /// <summary>When set, "not found" results are cached for this long (negative caching). Null disables.</summary>
    public TimeSpan? NegativeTtl { get; init; }
    public bool UseL1 { get; init; } = true;
    public bool UseL2 { get; init; } = true;
}

public sealed class RedisOptions
{
    /// <summary>
    /// Command timeouts are 250 ms: Redis answers in about 1 ms, and a longer timeout makes every in-flight request hold an
    /// admission permit while Redis hangs (S11 failed with 1 s timeouts and the 128+64 feed limiter; see ADR-0010).
    /// </summary>
    public string Configuration { get; set; } = "localhost:6379,abortConnect=false,connectTimeout=2000,syncTimeout=250,asyncTimeout=250";
    /// <summary>Consecutive failures that open the Redis circuit.</summary>
    public int FailureThreshold { get; set; } = 3;
    public int OpenSeconds { get; set; } = 5;
    public long L1SizeLimit { get; set; } = 100_000;
}

public static class Ttl
{
    public static TimeSpan WithJitter(TimeSpan ttl, double fraction)
    {
        if (fraction <= 0) return ttl;
        var factor = 1 + (Random.Shared.NextDouble() * 2 - 1) * fraction;
        return TimeSpan.FromMilliseconds(Math.Max(1, ttl.TotalMilliseconds * factor));
    }
}

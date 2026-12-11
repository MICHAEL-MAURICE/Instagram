using Instagram.Contracts;

namespace Instagram.Feed.Core;

public sealed class CelebrityPolicyOptions
{
    /// <summary>Follower count at which an account is promoted. Tunable; not a universal constant.</summary>
    public long EnterFollowers { get; set; } = 10_000;
    /// <summary>Hysteresis: demote only below this, preventing flapping around the threshold.</summary>
    public long ExitFollowers { get; set; } = 7_500;
    /// <summary>Daily feed-row write budget per author; frequent posters with many active followers are promoted earlier.</summary>
    public long MaxDailyFanOutWrites { get; set; } = 200_000;
    /// <summary>When the fan-out queue is lagging beyond this, thresholds are scaled down (adaptive).</summary>
    public double QueueLagPressureMs { get; set; } = 30_000;
    public double PressureThresholdFactor { get; set; } = 0.5;
    /// <summary>Seconds an account stays in Promoting/Demoting so every feed instance refreshes its directory.</summary>
    public int TransitionGraceSeconds { get; set; } = 90;
}

public sealed record AuthorStats(long Followers, double PostsPerDay, double ActiveFollowerRatio, double FanOutQueueLagMs);

public sealed record ClassificationDecision(CelebrityState Target, string Reason, long EstimatedDailyWrites);

/// <summary>
/// Decides whether an author should be served by push or pull. Considers follower count,
/// posting frequency x active followers (= real write amplification), and current fan-out queue
/// pressure. Uses hysteresis and two-phase transitions (Promoting / Demoting).
/// </summary>
public sealed class CelebrityClassifier(CelebrityPolicyOptions options)
{
    public ClassificationDecision Evaluate(CelebrityState current, AuthorStats stats, DateTimeOffset stateSince, DateTimeOffset now)
    {
        var pressure = stats.FanOutQueueLagMs > options.QueueLagPressureMs ? options.PressureThresholdFactor : 1.0;
        var enter = (long)(options.EnterFollowers * pressure);
        var exit = (long)(options.ExitFollowers * pressure);
        var dailyWrites = (long)(stats.Followers * Math.Clamp(stats.ActiveFollowerRatio, 0, 1) * Math.Max(stats.PostsPerDay, 0.1));
        var overBudget = dailyWrites > options.MaxDailyFanOutWrites * pressure;
        var graceElapsed = now - stateSince >= TimeSpan.FromSeconds(options.TransitionGraceSeconds);

        bool wantsPull = stats.Followers >= enter || overBudget;
        bool clearlyRegular = stats.Followers < exit && dailyWrites < options.MaxDailyFanOutWrites * pressure * 0.8;

        return current switch
        {
            CelebrityState.Regular when wantsPull =>
                new(CelebrityState.Promoting, stats.Followers >= enter ? $"followers {stats.Followers} >= {enter}" : $"daily fan-out writes {dailyWrites} over budget", dailyWrites),
            CelebrityState.Promoting when graceElapsed => new(CelebrityState.Celebrity, "promotion grace elapsed", dailyWrites),
            CelebrityState.Celebrity when clearlyRegular => new(CelebrityState.Demoting, $"followers {stats.Followers} < {exit}", dailyWrites),
            CelebrityState.Demoting when graceElapsed => new(CelebrityState.Regular, "demotion grace elapsed", dailyWrites),
            _ => new(current, "unchanged", dailyWrites)
        };
    }

    /// <summary>Follower hash buckets for an account: next power of two of followers/target, capped.</summary>
    public static int FollowerBucketsFor(long followers, long targetPerBucket = 50_000, int max = 4096)
    {
        var needed = (int)Math.Min(max, Math.Max(1, (followers + targetPerBucket - 1) / targetPerBucket));
        var b = 1;
        while (b < needed) b <<= 1;
        return Math.Min(b, max);
    }
}

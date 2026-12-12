namespace Instagram.Feed.Core;

public enum FeedStrategy
{
    /// <summary>Fan-out on read: every followee's recent posts are fetched and merged per request.</summary>
    Pull,
    /// <summary>Fan-out on write: every post is copied into every follower's feed, including celebrities'.</summary>
    Push,
    /// <summary>Push for regular authors, pull (merge-on-read) for celebrity authors.</summary>
    Hybrid
}

public enum VisibilityMode
{
    /// <summary>Post status and privacy are read from Cassandra (LOCAL_QUORUM) for every page. No staleness.</summary>
    Strict,
    /// <summary>Post metadata from the tiered cache with event-driven invalidation; staleness bounded by L1 TTL if an invalidation is lost.</summary>
    Cached
}

public sealed class FeedOptions
{
    public FeedStrategy Strategy { get; set; } = FeedStrategy.Hybrid;
    public VisibilityMode Visibility { get; set; } = VisibilityMode.Strict;
    public int PageSize { get; set; } = 20;
    public int MaxPageSize { get; set; } = 50;
    /// <summary>Max celebrities merged per request (bounded read cost).</summary>
    public int MaxCelebritiesMerged { get; set; } = 100;
    /// <summary>Recent posts read per celebrity (bounded partition read).</summary>
    public int CelebrityPostsPerAuthor { get; set; } = 20;
    /// <summary>Max followees fetched in the pure pull strategy.</summary>
    public int PullMaxFollowees { get; set; } = 1000;
    public int PullPostsPerAuthor { get; set; } = 10;
    public int PullConcurrency { get; set; } = 32;
    /// <summary>How many 7-day feed buckets the push reader walks back.</summary>
    public int MaxFeedBuckets { get; set; } = 5;
    /// <summary>Entries kept in the Redis precomputed feed (ZSET) per active user.</summary>
    public int RedisFeedLength { get; set; } = 500;
    public int RedisFeedTtlHours { get; set; } = 48;
    public int FirstPageCacheSeconds { get; set; } = 15;
    public int RankingTimeoutMs { get; set; } = 150;
    /// <summary>Consecutive ranking failures before the breaker opens (must exceed a single burst of concurrent timeouts).</summary>
    public int RankingCircuitFailures { get; set; } = 25;
    public int RankingCircuitOpenSeconds { get; set; } = 3;
    public bool RankingEnabled { get; set; } = true;
    public string RankingAlgorithm { get; set; } = "weighted";
    /// <summary>Extra windows read when filtering removed most of a page.</summary>
    public int MaxFillIterations { get; set; } = 3;
}

public sealed class FanOutOptions
{
    public int FollowerPageSize { get; set; } = 1000;
    public int BatchWriteConcurrency { get; set; } = 64;
    /// <summary>Consistency for feed_by_viewer inserts. Feed rows are re-derivable, so LOCAL_ONE is acceptable.</summary>
    public string FeedWriteConsistency { get; set; } = "LocalOne";
    public int BackfillPosts { get; set; } = 20;
}

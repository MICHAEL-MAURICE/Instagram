using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.Feed.Core;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Instagram.Social.Data;

/// <summary>
/// Precomputed feed cache: one Redis ZSET per *active* viewer (score = post time ms, member =
/// "postId|authorId"), capped at N entries, expiring after inactivity. Fan-out only touches keys
/// that already exist ("warm"), so inactive users cost nothing in memory; their durable feed is in
/// Cassandra and is loaded on their next read. A "__complete" sentinel records that the ZSET holds
/// the entire (bounded) feed so older pages need not fall through to Cassandra.
/// </summary>
public sealed class FeedCache(RedisCircuit redis, IOptions<FeedOptions> options)
{
    private const string Complete = "__complete";

    // KEYS[1]=feed key, KEYS[2]=first-page key; ARGV[1]=score ARGV[2]=member ARGV[3]=max length
    private static readonly LuaScript AddIfWarm = LuaScript.Prepare("""
        if redis.call('EXISTS', @feed) == 1 then
          redis.call('ZADD', @feed, @score, @member)
          local removed = redis.call('ZREMRANGEBYRANK', @feed, 0, -(tonumber(@max) + 2))
          if removed > 0 then redis.call('ZREM', @feed, '__complete') end
        end
        redis.call('DEL', @page)
        return 1
        """);

    public bool IsAvailable => redis.IsAvailable;

    public static RedisKey FeedKey(Guid viewer) => $"feed:{viewer:N}";
    public static RedisKey PageKey(Guid viewer) => $"feedpage:{viewer:N}";

    public static double Score(Guid postId) => Buckets.TimeOf(postId).ToUnixTimeMilliseconds();

    /// <summary>Push one post into many warm feeds (pipelined). Returns false if Redis is unavailable.</summary>
    public async Task<bool> AddToWarmFeedsAsync(IReadOnlyList<Guid> viewers, Guid postId, Guid authorId)
    {
        if (!redis.IsAvailable) return false;
        var member = $"{postId:N}|{authorId:N}";
        var score = Score(postId);
        var max = options.Value.RedisFeedLength;
        var db = redis.Multiplexer.GetDatabase();
        try
        {
            var tasks = new Task[viewers.Count];
            for (var i = 0; i < viewers.Count; i++)
                tasks[i] = AddIfWarm.EvaluateAsync(db, new { feed = FeedKey(viewers[i]), page = PageKey(viewers[i]), score, member, max });
            await Task.WhenAll(tasks);
            redis.Success();
            return true;
        }
        catch (Exception ex) when (Instagram.BuildingBlocks.Caching.RedisCircuit.IsCacheFailure(ex)) { redis.Failure(ex); return false; }
    }

    /// <returns>null when the feed is not cached (cold) or Redis is unavailable; otherwise entries strictly older than the cursor.</returns>
    public async Task<(IReadOnlyList<FeedEntry> Entries, bool Complete)?> ReadAsync(Guid viewer, Guid? before, int count)
    {
        var max = before is { } b ? Score(b) : double.PositiveInfinity;
        return await redis.TryAsync<(IReadOnlyList<FeedEntry>, bool)?>(async db =>
        {
            var key = FeedKey(viewer);
            // Fetch a little extra so equal-score neighbours of the cursor can be excluded exactly.
            var tx = db.CreateBatch();
            var range = tx.SortedSetRangeByScoreWithScoresAsync(key, 1, max, Exclude.None, Order.Descending, 0, count + 5);
            var complete = tx.SortedSetScoreAsync(key, Complete);
            var exists = tx.KeyExistsAsync(key);
            tx.Execute();
            if (!await exists) return null;
            var entries = new List<FeedEntry>(count);
            foreach (var e in await range)
            {
                var s = e.Element.ToString();
                var sep = s.IndexOf('|');
                if (sep < 0) continue;
                var postId = Guid.ParseExact(s[..sep], "N");
                if (before is { } cursor && (postId == cursor || (e.Score == max && postId.CompareTo(cursor) > 0))) continue;
                entries.Add(new FeedEntry(postId, Guid.ParseExact(s[(sep + 1)..], "N")));
                if (entries.Count == count) break;
            }
            return (entries, (await complete).HasValue);
        });
    }

    /// <summary>Warm a viewer's cache from the durable Cassandra feed.</summary>
    public async Task PopulateAsync(Guid viewer, IReadOnlyList<FeedEntry> entries, bool complete)
    {
        var ttl = TimeSpan.FromHours(options.Value.RedisFeedTtlHours);
        await redis.TryAsync(async db =>
        {
            var key = FeedKey(viewer);
            var batch = db.CreateBatch();
            var items = entries.Select(e => new SortedSetEntry($"{e.PostId:N}|{e.AuthorId:N}", Score(e.PostId))).ToList();
            if (complete) items.Add(new SortedSetEntry(Complete, 0.5));
            if (items.Count == 0) items.Add(new SortedSetEntry(Complete, 0.5));
            var t1 = batch.SortedSetAddAsync(key, items.ToArray());
            var t2 = batch.KeyExpireAsync(key, ttl);
            batch.Execute();
            await Task.WhenAll(t1, t2);
            return true;
        });
    }

    public Task InvalidateAsync(Guid viewer) =>
        redis.TryAsync(db => db.KeyDeleteAsync([FeedKey(viewer), PageKey(viewer)]));

    // ----- first-page response cache (candidate window ids; visibility is always re-checked)
    public Task<RedisValue> GetFirstPageAsync(Guid viewer) => redis.TryAsync(db => db.StringGetAsync(PageKey(viewer)), RedisValue.Null);

    public Task SetFirstPageAsync(Guid viewer, string json) =>
        redis.TryAsync(db => db.StringSetAsync(PageKey(viewer), json, Ttl.WithJitter(TimeSpan.FromSeconds(options.Value.FirstPageCacheSeconds), 0.2)));
}

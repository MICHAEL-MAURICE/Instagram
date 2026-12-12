using Cassandra;
using Instagram.BuildingBlocks.Cassandra;

namespace Instagram.Social.Data;

/// <summary>Owner: feed module. Table: feed_by_viewer (precomputed push feed, durable copy behind the Redis ZSET).</summary>
public sealed class FeedRepository(CassandraSessionProvider db)
{
    public async Task InsertAsync(Guid viewer, Guid postId, Guid authorId, ConsistencyLevel cl)
    {
        var ps = await db.PrepareAsync("INSERT INTO feed_by_viewer (viewer_id, bucket, post_id, author_id) VALUES (?,?,?,?)");
        await db.ExecuteAsync(ps.Bind(viewer, Buckets.Time(postId, Buckets.FeedDays), postId, authorId).SetConsistencyLevel(cl).SetIdempotence(true), "feed.insert");
    }

    public async Task<IReadOnlyList<FeedEntry>> ReadAsync(Guid viewer, Guid? before, int limit, int maxBuckets, ConsistencyLevel cl = ConsistencyLevel.LocalOne)
    {
        var start = before is { } b ? Buckets.Time(b, Buckets.FeedDays) : Buckets.Time(DateTimeOffset.UtcNow, Buckets.FeedDays);
        var result = new List<FeedEntry>(limit);
        for (var bucket = start; bucket > start - maxBuckets && result.Count < limit; bucket--)
        {
            RowSet rs = before is { } cursor && bucket == start
                ? await db.ExecuteAsync("feed.read", "SELECT post_id, author_id FROM feed_by_viewer WHERE viewer_id=? AND bucket=? AND post_id < ? LIMIT ?", cl, true, viewer, bucket, cursor, limit - result.Count)
                : await db.ExecuteAsync("feed.read", "SELECT post_id, author_id FROM feed_by_viewer WHERE viewer_id=? AND bucket=? LIMIT ?", cl, true, viewer, bucket, limit - result.Count);
            result.AddRange(rs.Select(r => new FeedEntry(r.GetValue<Guid>("post_id"), r.GetValue<Guid>("author_id"))));
        }
        return result;
    }

    public Task DeleteAsync(Guid viewer, Guid postId) =>
        db.ExecuteAsync("feed.delete", "DELETE FROM feed_by_viewer WHERE viewer_id=? AND bucket=? AND post_id=?", ConsistencyLevel.LocalOne, true, viewer, Buckets.Time(postId, Buckets.FeedDays), postId);

    // ----- fan-out checkpoints
    public async Task<(byte[]? PagingState, int Pages, bool Completed)?> GetProgressAsync(Guid postId, int bucket)
    {
        var rs = await db.ExecuteAsync("fanout.progress.get", "SELECT paging_state, pages_published, completed FROM fanout_progress WHERE post_id=? AND bucket=?", ConsistencyLevel.LocalQuorum, true, postId, bucket);
        return rs.FirstOrDefault() is { } r ? (r.Get<byte[]>("paging_state"), r.Get<int>("pages_published"), r.Get<bool>("completed")) : null;
    }

    public Task SaveProgressAsync(Guid postId, int bucket, byte[]? pagingState, int pages, long enqueued, bool completed) =>
        db.ExecuteAsync("fanout.progress.put", "INSERT INTO fanout_progress (post_id, bucket, paging_state, pages_published, followers_enqueued, completed, updated_at) VALUES (?,?,?,?,?,?,?)",
            ConsistencyLevel.LocalQuorum, true, postId, bucket, pagingState, pages, enqueued, completed, DateTimeOffset.UtcNow);
}

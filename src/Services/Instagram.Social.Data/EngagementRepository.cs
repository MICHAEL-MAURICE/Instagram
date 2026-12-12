using Cassandra;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.Contracts;

namespace Instagram.Social.Data;

/// <summary>
/// Owner: engagement module. Tables: likes_by_post, post_counters, comments_by_post.
/// Likes are idempotent through an LWT on the like row; the counter is only incremented when
/// the LWT applied. If the counter write then fails, a reconciliation task records the repair.
/// </summary>
public sealed class EngagementRepository(CassandraSessionProvider db, CassandraOutbox outbox, ReconciliationRepository reconciliation)
{
    public async Task<bool> LikeAsync(Guid postId, Guid postAuthor, Guid userId)
    {
        var bucket = Buckets.Hash(userId, Buckets.LikeBuckets);
        var rs = await db.ExecuteAsync("likes.insert", "INSERT INTO likes_by_post (post_id, bucket, user_id, liked_at) VALUES (?,?,?,?) IF NOT EXISTS",
            ConsistencyLevel.LocalQuorum, false, postId, bucket, userId, DateTimeOffset.UtcNow);
        var applied = rs.First().GetValue<bool>("[applied]");
        // Reverse index (idempotent upsert). Also re-applied when the LWT did not apply, so a client retry
        // after a failure between the two writes heals the index.
        await db.ExecuteAsync("likes.by_user.insert", "INSERT INTO likes_by_user (user_id, post_bucket, post_id, liked_at) VALUES (?,?,?,?)",
            ConsistencyLevel.LocalQuorum, true, userId, Buckets.Time(postId, Buckets.PostsByAuthorDays), postId, DateTimeOffset.UtcNow);
        if (!applied) return false;
        await CounterOrRepairAsync(postId, "likes", +1);
        await outbox.ExecuteAtomicAsync("likes.event", [], new PostLiked(postId, postAuthor, userId, DateTimeOffset.UtcNow));
        return true;
    }

    public async Task<bool> UnlikeAsync(Guid postId, Guid postAuthor, Guid userId)
    {
        var bucket = Buckets.Hash(userId, Buckets.LikeBuckets);
        var rs = await db.ExecuteAsync("likes.delete", "DELETE FROM likes_by_post WHERE post_id=? AND bucket=? AND user_id=? IF EXISTS",
            ConsistencyLevel.LocalQuorum, false, postId, bucket, userId);
        var applied = rs.First().GetValue<bool>("[applied]");
        await db.ExecuteAsync("likes.by_user.delete", "DELETE FROM likes_by_user WHERE user_id=? AND post_bucket=? AND post_id=?",
            ConsistencyLevel.LocalQuorum, true, userId, Buckets.Time(postId, Buckets.PostsByAuthorDays), postId);
        if (!applied) return false;
        await CounterOrRepairAsync(postId, "likes", -1);
        await outbox.ExecuteAtomicAsync("likes.event", [], new PostUnliked(postId, postAuthor, userId, DateTimeOffset.UtcNow));
        return true;
    }

    /// <summary>Which of these posts the user liked: one IN query per 30-day post bucket (usually 1-2) on likes_by_user,
    /// instead of one point read per post on likes_by_post.</summary>
    public async Task<IReadOnlySet<Guid>> LikedByAsync(Guid userId, IEnumerable<Guid> postIds)
    {
        var groups = postIds.Distinct().GroupBy(p => Buckets.Time(p, Buckets.PostsByAuthorDays)).ToList();
        var results = await Task.WhenAll(groups.Select(async g =>
        {
            var rs = await db.ExecuteAsync("likes.by_user.page", "SELECT post_id FROM likes_by_user WHERE user_id=? AND post_bucket=? AND post_id IN ?",
                ConsistencyLevel.LocalOne, true, userId, g.Key, g.ToList());
            return rs.Select(r => r.GetValue<Guid>("post_id")).ToList();
        }));
        return results.SelectMany(x => x).ToHashSet();
    }

    /// <summary>Point read on the source-of-truth table (used where a single answer must be authoritative).</summary>
    public async Task<bool> HasLikedAsync(Guid userId, Guid postId)
    {
        var rs = await db.ExecuteAsync("likes.get", "SELECT user_id FROM likes_by_post WHERE post_id=? AND bucket=? AND user_id=?", ConsistencyLevel.LocalQuorum, true,
            postId, Buckets.Hash(userId, Buckets.LikeBuckets), userId);
        return rs.Any();
    }

    public async Task<IReadOnlyDictionary<Guid, (long Likes, long Comments)>> GetCountsAsync(IEnumerable<Guid> postIds)
    {
        var res = await Task.WhenAll(postIds.Distinct().Select(async p =>
        {
            var rs = await db.ExecuteAsync("counters.post.get", "SELECT likes, comments FROM post_counters WHERE post_id=?", ConsistencyLevel.LocalOne, true, p);
            var r = rs.FirstOrDefault();
            return (p, r is null ? (0L, 0L) : (r.Get<long>("likes"), r.Get<long>("comments")));
        }));
        return res.ToDictionary(x => x.p, x => x.Item2);
    }

    public async Task<long> CountLikesAsync(Guid postId)
    {
        long total = 0;
        for (var b = 0; b < Buckets.LikeBuckets; b++)
            total += (await db.ExecuteAsync("likes.count", "SELECT COUNT(*) FROM likes_by_post WHERE post_id=? AND bucket=?", ConsistencyLevel.LocalOne, true, postId, b)).First().GetValue<long>("count");
        return total;
    }

    public async Task<Comment> AddCommentAsync(Guid postId, Guid postAuthor, Guid authorId, string authorUsername, string body, Guid? commentId = null)
    {
        var id = commentId ?? Buckets.NewTimeUuid();
        var now = Buckets.TimeOf(id);
        var insert = (await db.PrepareAsync("INSERT INTO comments_by_post (post_id, bucket, comment_id, author_id, author_username, body, status) VALUES (?,?,?,?,?,?,?)"))
            .Bind(postId, Buckets.Time(now, Buckets.CommentDays), id, authorId, authorUsername, body, "Visible");
        var preview = body.Length > 80 ? body[..80] : body;
        await outbox.ExecuteAtomicAsync("comments.add", [insert], new CommentCreated(postId, postAuthor, id, authorId, preview, now));
        await CounterOrRepairAsync(postId, "comments", +1);
        return new Comment(id, postId, authorId, authorUsername, body, now);
    }

    public async Task<IReadOnlyList<Comment>> ListCommentsAsync(Guid postId, Guid? before, int limit, int maxBuckets = 6)
    {
        var start = before is { } b ? Buckets.Time(b, Buckets.CommentDays) : Buckets.Time(DateTimeOffset.UtcNow, Buckets.CommentDays);
        var result = new List<Comment>();
        for (var bucket = start; bucket > start - maxBuckets && result.Count < limit; bucket--)
        {
            RowSet rs = before is { } c && bucket == start
                ? await db.ExecuteAsync("comments.list", "SELECT comment_id, author_id, author_username, body, status FROM comments_by_post WHERE post_id=? AND bucket=? AND comment_id < ? LIMIT ?", ConsistencyLevel.LocalOne, true, postId, bucket, c, limit - result.Count)
                : await db.ExecuteAsync("comments.list", "SELECT comment_id, author_id, author_username, body, status FROM comments_by_post WHERE post_id=? AND bucket=? LIMIT ?", ConsistencyLevel.LocalOne, true, postId, bucket, limit - result.Count);
            result.AddRange(rs.Where(r => r.Get<string>("status") == "Visible").Select(r => new Comment(
                r.GetValue<Guid>("comment_id"), postId, r.GetValue<Guid>("author_id"), r.Get<string>("author_username") ?? "", r.Get<string>("body") ?? "", Buckets.TimeOf(r.GetValue<Guid>("comment_id")))));
        }
        return result;
    }

    public Task SetCounterAsync(Guid postId, string counter, long delta) =>
        counter is "likes" or "comments"
            ? db.ExecuteAsync($"counters.post.{counter}", $"UPDATE post_counters SET {counter} = {counter} + ? WHERE post_id=?", ConsistencyLevel.LocalQuorum, false, delta, postId)
            : throw new ArgumentOutOfRangeException(nameof(counter));

    private async Task CounterOrRepairAsync(Guid postId, string counter, long delta)
    {
        try { await SetCounterAsync(postId, counter, delta); }
        catch (Exception ex) when (ex is DriverException or TimeoutException)
        {
            // The source-of-truth row (like/comment) is written; record a durable repair for the derived counter.
            await reconciliation.AddAsync("post-counter-recount", postId, $"{{\"counter\":\"{counter}\"}}");
        }
    }
}

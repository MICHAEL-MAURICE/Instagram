using Cassandra;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.Contracts;

namespace Instagram.Social.Data;

/// <summary>Owner: post module. Tables: posts_by_id, posts_by_author, celebrity_recent_posts, posts_pending_media.</summary>
public sealed class PostRepository(CassandraSessionProvider db, CassandraOutbox outbox)
{
    private const string Cols = "post_id, author_id, caption, media_ids, media_json, status, author_private, created_at";

    public async Task CreatePendingAsync(Post post)
    {
        var batch = new BatchStatement().SetBatchType(BatchType.Logged);
        batch.Add((await db.PrepareAsync($"INSERT INTO posts_by_id ({Cols}, updated_at) VALUES (?,?,?,?,?,?,?,?,?)"))
            .Bind(post.PostId, post.AuthorId, post.Caption, post.MediaIds.ToList(), Json.Serialize(post.Media), post.Status, post.AuthorPrivate, post.CreatedAt, DateTimeOffset.UtcNow));
        foreach (var m in post.MediaIds)
            batch.Add((await db.PrepareAsync("INSERT INTO posts_pending_media (media_id, post_id) VALUES (?,?)")).Bind(m, post.PostId));
        await db.ExecuteAsync(batch.SetConsistencyLevel(ConsistencyLevel.LocalQuorum), "posts.create_pending");
    }

    /// <summary>
    /// Publish atomically: status flip + author timeline row + (for pulled authors) celebrity row +
    /// PostPublished outbox event, all in one logged batch. Re-running it rewrites identical rows, so
    /// a duplicate publish only produces a duplicate (harmless, idempotently-consumed) event.
    /// </summary>
    public async Task PublishAsync(Post post, IReadOnlyList<StoredMedia> media, CelebrityState authorState)
    {
        var stmts = new List<Statement>
        {
            (await db.PrepareAsync("UPDATE posts_by_id SET status=?, media_json=?, updated_at=? WHERE post_id=?"))
                .Bind(PostStatus.Published, Json.Serialize(media), DateTimeOffset.UtcNow, post.PostId),
            (await db.PrepareAsync("INSERT INTO posts_by_author (author_id, bucket, post_id, status) VALUES (?,?,?,?)"))
                .Bind(post.AuthorId, Buckets.Time(post.CreatedAt, Buckets.PostsByAuthorDays), post.PostId, PostStatus.Published)
        };
        if (authorState.IsPulled())
            stmts.Add((await db.PrepareAsync("INSERT INTO celebrity_recent_posts (author_id, post_id) VALUES (?,?)")).Bind(post.AuthorId, post.PostId));
        foreach (var m in post.MediaIds)
            stmts.Add((await db.PrepareAsync("DELETE FROM posts_pending_media WHERE media_id=? AND post_id=?")).Bind(m, post.PostId));
        await outbox.ExecuteAtomicAsync("posts.publish", stmts, new PostPublished(post.PostId, post.AuthorId, post.CreatedAt, authorState, post.AuthorPrivate));
    }

    /// <summary>Seeder path: write a published post without events (load-test data generation).</summary>
    public async Task SeedPublishedAsync(Post post, bool celebrity)
    {
        var batch = new BatchStatement().SetBatchType(BatchType.Logged);
        batch.Add((await db.PrepareAsync($"INSERT INTO posts_by_id ({Cols}, updated_at) VALUES (?,?,?,?,?,?,?,?,?)"))
            .Bind(post.PostId, post.AuthorId, post.Caption, post.MediaIds.ToList(), Json.Serialize(post.Media), PostStatus.Published, post.AuthorPrivate, post.CreatedAt, post.CreatedAt));
        batch.Add((await db.PrepareAsync("INSERT INTO posts_by_author (author_id, bucket, post_id, status) VALUES (?,?,?,?)"))
            .Bind(post.AuthorId, Buckets.Time(post.CreatedAt, Buckets.PostsByAuthorDays), post.PostId, PostStatus.Published));
        if (celebrity)
            batch.Add((await db.PrepareAsync("INSERT INTO celebrity_recent_posts (author_id, post_id) VALUES (?,?)")).Bind(post.AuthorId, post.PostId));
        await db.ExecuteAsync(batch.SetConsistencyLevel(ConsistencyLevel.LocalOne), "posts.seed");
    }

    public async Task<Post?> GetAsync(Guid postId, ConsistencyLevel cl = ConsistencyLevel.LocalQuorum)
    {
        var rs = await db.ExecuteAsync("posts.get", $"SELECT {Cols} FROM posts_by_id WHERE post_id=?", cl, true, postId);
        return rs.FirstOrDefault() is { } r ? Map(r) : null;
    }

    /// <summary>Parallel token-aware point reads (preferred over IN on partition keys, which overloads one coordinator).</summary>
    public async Task<IReadOnlyDictionary<Guid, Post>> GetManyAsync(IEnumerable<Guid> ids, ConsistencyLevel cl = ConsistencyLevel.LocalQuorum)
    {
        var results = await Task.WhenAll(ids.Distinct().Select(id => GetAsync(id, cl)));
        return results.Where(p => p is not null).ToDictionary(p => p!.PostId, p => p!);
    }

    /// <summary>Author timeline newest-first, walking 30-day buckets backwards. Bounded by limit and maxBuckets.</summary>
    public async Task<IReadOnlyList<(Guid PostId, string Status)>> GetByAuthorAsync(Guid author, Guid? before, int limit, int maxBuckets = 13)
    {
        var start = before is { } b ? Buckets.Time(b, Buckets.PostsByAuthorDays) : Buckets.Time(DateTimeOffset.UtcNow, Buckets.PostsByAuthorDays);
        var result = new List<(Guid, string)>(limit);
        for (var bucket = start; bucket > start - maxBuckets && result.Count < limit; bucket--)
        {
            RowSet rs = before is { } cursor && bucket == start
                ? await db.ExecuteAsync("posts.by_author", "SELECT post_id, status FROM posts_by_author WHERE author_id=? AND bucket=? AND post_id < ? LIMIT ?", ConsistencyLevel.LocalOne, true, author, bucket, cursor, limit - result.Count)
                : await db.ExecuteAsync("posts.by_author", "SELECT post_id, status FROM posts_by_author WHERE author_id=? AND bucket=? LIMIT ?", ConsistencyLevel.LocalOne, true, author, bucket, limit - result.Count);
            result.AddRange(rs.Select(r => (r.GetValue<Guid>("post_id"), r.Get<string>("status") ?? "")));
        }
        return result;
    }

    public async Task<IReadOnlyList<Guid>> GetCelebrityRecentAsync(Guid author, int limit)
    {
        var rs = await db.ExecuteAsync("posts.celebrity_recent", "SELECT post_id FROM celebrity_recent_posts WHERE author_id=? LIMIT ?", ConsistencyLevel.LocalOne, true, author, limit);
        return rs.Select(r => r.GetValue<Guid>("post_id")).ToList();
    }

    public async Task<IReadOnlyList<Guid>> GetPendingForMediaAsync(Guid mediaId)
    {
        var rs = await db.ExecuteAsync("posts.pending", "SELECT post_id FROM posts_pending_media WHERE media_id=?", ConsistencyLevel.LocalQuorum, true, mediaId);
        return rs.Select(r => r.GetValue<Guid>("post_id")).ToList();
    }

    /// <summary>Soft delete (status tombstone first, at LOCAL_QUORUM) + PostDeleted event for async cleanup.</summary>
    public async Task DeleteAsync(Post post)
    {
        var now = DateTimeOffset.UtcNow;
        var stmts = new List<Statement>
        {
            (await db.PrepareAsync("UPDATE posts_by_id SET status=?, updated_at=? WHERE post_id=?")).Bind(PostStatus.Deleted, now, post.PostId),
            (await db.PrepareAsync("DELETE FROM posts_by_author WHERE author_id=? AND bucket=? AND post_id=?")).Bind(post.AuthorId, Buckets.Time(post.CreatedAt, Buckets.PostsByAuthorDays), post.PostId),
            (await db.PrepareAsync("DELETE FROM celebrity_recent_posts WHERE author_id=? AND post_id=?")).Bind(post.AuthorId, post.PostId)
        };
        await outbox.ExecuteAtomicAsync("posts.delete", stmts, new PostDeleted(post.PostId, post.AuthorId, post.MediaIds, now));
    }

    public Task SetStatusAsync(Guid postId, string status) =>
        db.ExecuteAsync("posts.status", "UPDATE posts_by_id SET status=?, updated_at=? WHERE post_id=?", ConsistencyLevel.LocalQuorum, true, status, DateTimeOffset.UtcNow, postId);

    private static Post Map(Row r) => new(
        r.GetValue<Guid>("post_id"), r.GetValue<Guid>("author_id"), r.Get<string>("caption"),
        r.IsNull("media_ids") ? [] : r.GetValue<IEnumerable<Guid>>("media_ids").ToList(),
        Json.Media(r.Get<string>("media_json")), r.Get<string>("status") ?? "", r.Get<bool>("author_private"),
        r.GetValue<DateTimeOffset>("created_at"));
}

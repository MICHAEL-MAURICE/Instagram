using Cassandra;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.Contracts;

namespace Instagram.Social.Data;

/// <summary>
/// Owner: graph module. Tables: following_by_user, followers_by_user, follow_requests_by_target, blocks_by_user.
/// Both edge directions + the outbox event are written in one LOGGED batch, so the two
/// denormalised views cannot permanently diverge (batchlog guarantees eventual application).
/// </summary>
public sealed class GraphRepository(CassandraSessionProvider db, CassandraOutbox outbox)
{
    public const int MaxFollowing = 7500;

    public async Task<int?> GetFollowBucketAsync(Guid follower, Guid followee)
    {
        var rs = await db.ExecuteAsync("graph.following.get", "SELECT follower_bucket FROM following_by_user WHERE user_id=? AND followee_id=?", ConsistencyLevel.LocalQuorum, true, follower, followee);
        return rs.FirstOrDefault() is { } r ? r.Get<int>("follower_bucket") : null;
    }

    public async Task<bool> IsFollowingAsync(Guid follower, Guid followee) => await GetFollowBucketAsync(follower, followee) is not null;

    /// <returns>false if the edge already existed (idempotent).</returns>
    public async Task<bool> FollowAsync(Guid follower, Guid followee, int followeeBuckets, DateTimeOffset? at = null)
    {
        if (await IsFollowingAsync(follower, followee)) return false;
        var now = at ?? DateTimeOffset.UtcNow;
        var bucket = Buckets.Hash(follower, followeeBuckets);
        var s1 = (await db.PrepareAsync("INSERT INTO following_by_user (user_id, followee_id, follower_bucket, followed_at) VALUES (?,?,?,?)")).Bind(follower, followee, bucket, now);
        var s2 = (await db.PrepareAsync("INSERT INTO followers_by_user (user_id, bucket, follower_id, followed_at) VALUES (?,?,?,?)")).Bind(followee, bucket, follower, now);
        var s3 = (await db.PrepareAsync("DELETE FROM follow_requests_by_target WHERE target_id=? AND requester_id=?")).Bind(followee, follower);
        await outbox.ExecuteAtomicAsync("graph.follow", [s1, s2, s3], new UserFollowed(follower, followee, now));
        return true;
    }

    /// <summary>Bulk edge insert used by the load-test seeder (no events, no counters).</summary>
    public async Task SeedFollowAsync(Guid follower, Guid followee, int followeeBuckets, DateTimeOffset at)
    {
        var bucket = Buckets.Hash(follower, followeeBuckets);
        var batch = new BatchStatement().SetBatchType(BatchType.Unlogged);
        batch.Add((await db.PrepareAsync("INSERT INTO following_by_user (user_id, followee_id, follower_bucket, followed_at) VALUES (?,?,?,?)")).Bind(follower, followee, bucket, at));
        batch.Add((await db.PrepareAsync("INSERT INTO followers_by_user (user_id, bucket, follower_id, followed_at) VALUES (?,?,?,?)")).Bind(followee, bucket, follower, at));
        await db.ExecuteAsync(batch.SetConsistencyLevel(ConsistencyLevel.LocalOne).SetIdempotence(true), "graph.seed");
    }

    public async Task<bool> UnfollowAsync(Guid follower, Guid followee)
    {
        var bucket = await GetFollowBucketAsync(follower, followee);
        if (bucket is null) return false;
        var s1 = (await db.PrepareAsync("DELETE FROM following_by_user WHERE user_id=? AND followee_id=?")).Bind(follower, followee);
        var s2 = (await db.PrepareAsync("DELETE FROM followers_by_user WHERE user_id=? AND bucket=? AND follower_id=?")).Bind(followee, bucket.Value, follower);
        await outbox.ExecuteAtomicAsync("graph.unfollow", [s1, s2], new UserUnfollowed(follower, followee, DateTimeOffset.UtcNow));
        return true;
    }

    public async Task<IReadOnlyList<Guid>> GetFollowingAsync(Guid user, int limit = MaxFollowing, ConsistencyLevel cl = ConsistencyLevel.LocalQuorum)
    {
        var stmt = (await db.PrepareAsync("SELECT followee_id FROM following_by_user WHERE user_id=? LIMIT ?")).Bind(user, limit).SetConsistencyLevel(cl).SetIdempotence(true).SetPageSize(5000);
        var rs = await db.ExecuteAsync(stmt, "graph.following.list");
        return rs.Select(r => r.GetValue<Guid>("followee_id")).ToList();
    }

    /// <summary>One page of one follower bucket. Paging state lets fan-out checkpoint and resume.</summary>
    public async Task<(IReadOnlyList<Guid> Followers, byte[]? Next)> PageFollowersAsync(Guid user, int bucket, byte[]? pagingState, int pageSize)
    {
        var stmt = (await db.PrepareAsync("SELECT follower_id FROM followers_by_user WHERE user_id=? AND bucket=?"))
            .Bind(user, bucket).SetPageSize(pageSize).SetAutoPage(false).SetPagingState(pagingState)
            .SetConsistencyLevel(ConsistencyLevel.LocalOne).SetIdempotence(true);
        var rs = await db.ExecuteAsync(stmt, "graph.followers.page");
        var list = new List<Guid>(pageSize);
        foreach (var r in rs) list.Add(r.GetValue<Guid>("follower_id"));
        return (list, rs.PagingState);
    }

    public async Task<long> CountFollowersAsync(Guid user, int buckets)
    {
        long total = 0;
        for (var b = 0; b < buckets; b++)
        {
            var rs = await db.ExecuteAsync("graph.followers.count", "SELECT COUNT(*) FROM followers_by_user WHERE user_id=? AND bucket=?", ConsistencyLevel.LocalOne, true, user, b);
            total += rs.First().GetValue<long>("count");
        }
        return total;
    }

    // ----- follow requests (private accounts)
    public Task RequestFollowAsync(Guid requester, Guid target) =>
        db.ExecuteAsync("graph.request", "INSERT INTO follow_requests_by_target (target_id, requester_id, requested_at) VALUES (?,?,?)", ConsistencyLevel.LocalQuorum, true, target, requester, DateTimeOffset.UtcNow);

    public async Task<bool> HasRequestAsync(Guid requester, Guid target) =>
        (await db.ExecuteAsync("graph.request.get", "SELECT requester_id FROM follow_requests_by_target WHERE target_id=? AND requester_id=?", ConsistencyLevel.LocalQuorum, true, target, requester)).Any();

    public Task DeleteRequestAsync(Guid requester, Guid target) =>
        db.ExecuteAsync("graph.request.delete", "DELETE FROM follow_requests_by_target WHERE target_id=? AND requester_id=?", ConsistencyLevel.LocalQuorum, true, target, requester);

    public async Task<IReadOnlyList<(Guid RequesterId, DateTimeOffset At)>> ListRequestsAsync(Guid target, int limit = 100)
    {
        var rs = await db.ExecuteAsync("graph.request.list", "SELECT requester_id, requested_at FROM follow_requests_by_target WHERE target_id=? LIMIT ?", ConsistencyLevel.LocalQuorum, true, target, limit);
        return rs.Select(r => (r.GetValue<Guid>("requester_id"), r.GetValue<DateTimeOffset>("requested_at"))).ToList();
    }

    // ----- blocks: both directions + removal of follow edges in both directions
    public async Task BlockAsync(Guid blocker, Guid blocked)
    {
        var now = DateTimeOffset.UtcNow;
        var stmts = new List<Statement>
        {
            (await db.PrepareAsync("INSERT INTO blocks_by_user (user_id, other_id, direction, created_at) VALUES (?,?,?,?)")).Bind(blocker, blocked, "blocked", now),
            (await db.PrepareAsync("INSERT INTO blocks_by_user (user_id, other_id, direction, created_at) VALUES (?,?,?,?)")).Bind(blocked, blocker, "blocked_by", now)
        };
        foreach (var (a, b) in new[] { (blocker, blocked), (blocked, blocker) })
        {
            if (await GetFollowBucketAsync(a, b) is { } bucket)
            {
                stmts.Add((await db.PrepareAsync("DELETE FROM following_by_user WHERE user_id=? AND followee_id=?")).Bind(a, b));
                stmts.Add((await db.PrepareAsync("DELETE FROM followers_by_user WHERE user_id=? AND bucket=? AND follower_id=?")).Bind(b, bucket, a));
            }
        }
        await outbox.ExecuteAtomicAsync("graph.block", stmts, new UserBlocked(blocker, blocked, now));
    }

    public async Task UnblockAsync(Guid blocker, Guid blocked)
    {
        var batch = new BatchStatement().SetBatchType(BatchType.Logged);
        batch.Add((await db.PrepareAsync("DELETE FROM blocks_by_user WHERE user_id=? AND other_id=?")).Bind(blocker, blocked));
        batch.Add((await db.PrepareAsync("DELETE FROM blocks_by_user WHERE user_id=? AND other_id=?")).Bind(blocked, blocker));
        await db.ExecuteAsync(batch.SetConsistencyLevel(ConsistencyLevel.LocalQuorum), "graph.unblock");
    }

    /// <summary>All users with a block relation to <paramref name="user"/> in either direction (one partition read).</summary>
    public async Task<IReadOnlySet<Guid>> GetBlockedSetAsync(Guid user)
    {
        var rs = await db.ExecuteAsync("graph.blocks", "SELECT other_id FROM blocks_by_user WHERE user_id=?", ConsistencyLevel.LocalQuorum, true, user);
        return rs.Select(r => r.GetValue<Guid>("other_id")).ToHashSet();
    }

    public async Task<bool> IsBlockedEitherWayAsync(Guid a, Guid b) =>
        (await db.ExecuteAsync("graph.block.get", "SELECT other_id FROM blocks_by_user WHERE user_id=? AND other_id=?", ConsistencyLevel.LocalQuorum, true, a, b)).Any();
}

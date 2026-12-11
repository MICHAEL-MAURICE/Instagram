using Cassandra;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.Contracts;

namespace Instagram.Social.Data;

/// <summary>Owner: profile module. Tables: users_by_id, users_by_username, user_counters, celebrity_accounts.</summary>
public sealed class UserRepository(CassandraSessionProvider db)
{
    private const string Cols = "user_id, username, display_name, bio, avatar_media_id, is_private, celebrity_state, celebrity_state_since, follower_buckets, created_at";

    public async Task<UserProfile?> GetAsync(Guid userId, ConsistencyLevel cl = ConsistencyLevel.LocalQuorum)
    {
        var rs = await db.ExecuteAsync("users.get", $"SELECT {Cols} FROM users_by_id WHERE user_id=?", cl, true, userId);
        return rs.FirstOrDefault() is { } r ? Map(r) : null;
    }

    public async Task<IReadOnlyDictionary<Guid, UserProfile>> GetManyAsync(IEnumerable<Guid> ids)
    {
        var tasks = ids.Distinct().Select(id => GetAsync(id)).ToList();
        var results = await Task.WhenAll(tasks);
        return results.Where(p => p is not null).ToDictionary(p => p!.UserId, p => p!);
    }

    public async Task<Guid?> GetIdByUsernameAsync(string username)
    {
        var rs = await db.ExecuteAsync("users.by_username", "SELECT user_id FROM users_by_username WHERE username=?", ConsistencyLevel.LocalQuorum, true, username.ToLowerInvariant());
        return rs.FirstOrDefault()?.GetValue<Guid>("user_id");
    }

    /// <summary>Idempotent: LWT insert so a redelivered UserRegistered never overwrites later profile edits.</summary>
    public async Task<bool> CreateAsync(Guid userId, string username, string displayName, DateTimeOffset at)
    {
        var rs = await db.ExecuteAsync("users.create",
            "INSERT INTO users_by_id (user_id, username, display_name, is_private, celebrity_state, celebrity_state_since, follower_buckets, created_at, updated_at) VALUES (?,?,?,?,?,?,?,?,?) IF NOT EXISTS",
            ConsistencyLevel.LocalQuorum, false, userId, username.ToLowerInvariant(), displayName, false, nameof(CelebrityState.Regular), at, 1, at, at);
        await db.ExecuteAsync("users.username", "INSERT INTO users_by_username (username, user_id) VALUES (?,?)", ConsistencyLevel.LocalQuorum, true, username.ToLowerInvariant(), userId);
        return rs.First().GetValue<bool>("[applied]");
    }

    public Task UpdateProfileAsync(Guid userId, string displayName, string? bio, bool isPrivate) =>
        db.ExecuteAsync("users.update", "UPDATE users_by_id SET display_name=?, bio=?, is_private=?, updated_at=? WHERE user_id=?",
            ConsistencyLevel.LocalQuorum, true, displayName, bio, isPrivate, DateTimeOffset.UtcNow, userId);

    public Task SetAvatarAsync(Guid userId, Guid mediaId) =>
        db.ExecuteAsync("users.avatar", "UPDATE users_by_id SET avatar_media_id=?, updated_at=? WHERE user_id=?", ConsistencyLevel.LocalQuorum, true, mediaId, DateTimeOffset.UtcNow, userId);

    public async Task SetCelebrityStateAsync(Guid userId, CelebrityState state, DateTimeOffset since)
    {
        var bucket = Buckets.Hash(userId, 16);
        var batch = new BatchStatement().SetBatchType(BatchType.Logged);
        batch.Add((await db.PrepareAsync("UPDATE users_by_id SET celebrity_state=?, celebrity_state_since=? WHERE user_id=?")).Bind(state.ToString(), since, userId));
        batch.Add(state == CelebrityState.Regular
            ? (await db.PrepareAsync("DELETE FROM celebrity_accounts WHERE bucket=? AND user_id=?")).Bind(bucket, userId)
            : (await db.PrepareAsync("INSERT INTO celebrity_accounts (bucket, user_id, state, since) VALUES (?,?,?,?)")).Bind(bucket, userId, state.ToString(), since));
        await db.ExecuteAsync(batch.SetConsistencyLevel(ConsistencyLevel.LocalQuorum), "users.celebrity_state");
    }

    public Task SetFollowerBucketsAsync(Guid userId, int buckets) =>
        db.ExecuteAsync("users.buckets", "UPDATE users_by_id SET follower_buckets=? WHERE user_id=?", ConsistencyLevel.LocalQuorum, true, buckets, userId);

    public async Task<IReadOnlyList<(Guid UserId, CelebrityState State, DateTimeOffset Since)>> GetCelebritiesAsync()
    {
        var list = new List<(Guid, CelebrityState, DateTimeOffset)>();
        for (var b = 0; b < 16; b++)
        {
            var rs = await db.ExecuteAsync("celebrities.list", "SELECT user_id, state, since FROM celebrity_accounts WHERE bucket=?", ConsistencyLevel.LocalQuorum, true, b);
            list.AddRange(rs.Select(r => (r.GetValue<Guid>("user_id"), Enum.Parse<CelebrityState>(r.GetValue<string>("state")), r.GetValue<DateTimeOffset>("since"))));
        }
        return list;
    }

    public async Task<UserCounts> GetCountsAsync(Guid userId)
    {
        var rs = await db.ExecuteAsync("counters.user.get", "SELECT followers, following, posts FROM user_counters WHERE user_id=?", ConsistencyLevel.LocalOne, true, userId);
        var r = rs.FirstOrDefault();
        return r is null ? new UserCounts(0, 0, 0) : new UserCounts(r.Get<long>("followers"), r.Get<long>("following"), r.Get<long>("posts"));
    }

    /// <summary>Counter updates are NOT idempotent: callers must de-duplicate (inbox) and accept approximate values; reconciled periodically.</summary>
    public Task IncrementAsync(Guid userId, string counter, long delta) =>
        counter is "followers" or "following" or "posts"
            ? db.ExecuteAsync($"counters.user.{counter}", $"UPDATE user_counters SET {counter} = {counter} + ? WHERE user_id=?", ConsistencyLevel.LocalQuorum, false, delta, userId)
            : throw new ArgumentOutOfRangeException(nameof(counter));

    private static UserProfile Map(Row r) => new(
        r.GetValue<Guid>("user_id"), r.GetValue<string>("username"), r.Get<string>("display_name") ?? "", r.Get<string>("bio"),
        r.IsNull("avatar_media_id") ? null : r.GetValue<Guid>("avatar_media_id"), r.Get<bool>("is_private"),
        Enum.TryParse<CelebrityState>(r.Get<string>("celebrity_state"), out var cs) ? cs : CelebrityState.Regular,
        r.IsNull("celebrity_state_since") ? DateTimeOffset.MinValue : r.GetValue<DateTimeOffset>("celebrity_state_since"),
        Math.Max(1, r.Get<int>("follower_buckets")), r.IsNull("created_at") ? DateTimeOffset.MinValue : r.GetValue<DateTimeOffset>("created_at"));
}

using Cassandra;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.Contracts;

namespace Instagram.Social.Data;

/// <summary>Owner: media pipeline. Tables: media_by_id, media_processing_steps, moderation_queue, replication_status.</summary>
public sealed class MediaRepository(CassandraSessionProvider db)
{
    private const string Cols = "media_id, owner_id, kind, status, progress, content_type, size_bytes, sha256, width, height, duration_ms, variants_json, moderation_state, moderation_reason, failure_reason, attempts, created_at, updated_at";

    public Task CreateQueuedAsync(Guid mediaId, Guid ownerId, MediaKind kind, string contentType, long size, string sha256) =>
        db.ExecuteAsync("media.create", "INSERT INTO media_by_id (media_id, owner_id, kind, status, progress, content_type, size_bytes, sha256, moderation_state, attempts, created_at, updated_at) VALUES (?,?,?,?,?,?,?,?,?,?,?,?) IF NOT EXISTS",
            ConsistencyLevel.LocalQuorum, false, mediaId, ownerId, kind.ToString(), MediaStatus.Queued, 0, contentType, size, sha256, "NotReviewed", 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    public Task SetProcessingAsync(Guid mediaId, int attempt) =>
        db.ExecuteAsync("media.processing", "UPDATE media_by_id SET status=?, attempts=?, updated_at=? WHERE media_id=?", ConsistencyLevel.LocalQuorum, true, MediaStatus.Processing, attempt, DateTimeOffset.UtcNow, mediaId);

    public Task SetProgressAsync(Guid mediaId, int progress) =>
        db.ExecuteAsync("media.progress", "UPDATE media_by_id SET progress=?, updated_at=? WHERE media_id=?", ConsistencyLevel.LocalOne, true, progress, DateTimeOffset.UtcNow, mediaId);

    public Task SetReadyAsync(Guid mediaId, int width, int height, int? durationMs, IReadOnlyList<MediaVariant> variants, string moderationState) =>
        db.ExecuteAsync("media.ready", "UPDATE media_by_id SET status=?, progress=100, width=?, height=?, duration_ms=?, variants_json=?, moderation_state=?, failure_reason=null, updated_at=? WHERE media_id=?",
            ConsistencyLevel.LocalQuorum, true, MediaStatus.Ready, width, height, durationMs, Json.Serialize(variants), moderationState, DateTimeOffset.UtcNow, mediaId);

    public Task SetFailedAsync(Guid mediaId, string reason) =>
        db.ExecuteAsync("media.failed", "UPDATE media_by_id SET status=?, failure_reason=?, updated_at=? WHERE media_id=?", ConsistencyLevel.LocalQuorum, true, MediaStatus.Failed, reason, DateTimeOffset.UtcNow, mediaId);

    public async Task SetFlaggedAsync(Guid mediaId, Guid ownerId, string reason, double score)
    {
        var batch = new BatchStatement().SetBatchType(BatchType.Logged);
        batch.Add((await db.PrepareAsync("UPDATE media_by_id SET status=?, moderation_state=?, moderation_reason=?, updated_at=? WHERE media_id=?"))
            .Bind(MediaStatus.Flagged, "PendingReview", reason, DateTimeOffset.UtcNow, mediaId));
        batch.Add((await db.PrepareAsync("INSERT INTO moderation_queue (state, media_id, owner_id, reason, score, created_at) VALUES (?,?,?,?,?,?)"))
            .Bind("PendingReview", mediaId, ownerId, reason, score, DateTimeOffset.UtcNow));
        await db.ExecuteAsync(batch.SetConsistencyLevel(ConsistencyLevel.LocalQuorum), "media.flagged");
    }

    public async Task ResolveModerationAsync(Guid mediaId, bool approved)
    {
        var batch = new BatchStatement().SetBatchType(BatchType.Logged);
        batch.Add((await db.PrepareAsync("UPDATE media_by_id SET status=?, moderation_state=?, updated_at=? WHERE media_id=?"))
            .Bind(approved ? MediaStatus.Ready : MediaStatus.Flagged, approved ? "Approved" : "Rejected", DateTimeOffset.UtcNow, mediaId));
        batch.Add((await db.PrepareAsync("DELETE FROM moderation_queue WHERE state=? AND media_id=?")).Bind("PendingReview", mediaId));
        await db.ExecuteAsync(batch.SetConsistencyLevel(ConsistencyLevel.LocalQuorum), "media.moderation.resolve");
    }

    public async Task<IReadOnlyList<(Guid MediaId, Guid OwnerId, string Reason, double Score)>> ListModerationAsync(int limit = 100)
    {
        var rs = await db.ExecuteAsync("media.moderation.list", "SELECT media_id, owner_id, reason, score FROM moderation_queue WHERE state=? LIMIT ?", ConsistencyLevel.LocalQuorum, true, "PendingReview", limit);
        return rs.Select(r => (r.GetValue<Guid>("media_id"), r.GetValue<Guid>("owner_id"), r.Get<string>("reason") ?? "", r.Get<double>("score"))).ToList();
    }

    public Task MarkDeletedAsync(Guid mediaId) =>
        db.ExecuteAsync("media.deleted", "UPDATE media_by_id SET status=?, updated_at=? WHERE media_id=?", ConsistencyLevel.LocalQuorum, true, MediaStatus.Deleted, DateTimeOffset.UtcNow, mediaId);

    public async Task<MediaRecord?> GetAsync(Guid mediaId, ConsistencyLevel cl = ConsistencyLevel.LocalQuorum)
    {
        var rs = await db.ExecuteAsync("media.get", $"SELECT {Cols} FROM media_by_id WHERE media_id=?", cl, true, mediaId);
        return rs.FirstOrDefault() is { } r ? Map(r) : null;
    }

    public async Task<IReadOnlyDictionary<Guid, MediaRecord>> GetManyAsync(IEnumerable<Guid> ids)
    {
        var results = await Task.WhenAll(ids.Distinct().Select(id => GetAsync(id)));
        return results.Where(m => m is not null).ToDictionary(m => m!.MediaId, m => m!);
    }

    // ----- processing checkpoints (crash recovery: completed deterministic steps are skipped)
    public async Task<IReadOnlyDictionary<string, string>> GetStepsAsync(Guid mediaId)
    {
        var rs = await db.ExecuteAsync("media.steps", "SELECT step, object_key FROM media_processing_steps WHERE media_id=?", ConsistencyLevel.LocalQuorum, true, mediaId);
        return rs.ToDictionary(r => r.GetValue<string>("step"), r => r.Get<string>("object_key") ?? "");
    }

    public Task MarkStepAsync(Guid mediaId, string step, string objectKey) =>
        db.ExecuteAsync("media.step.put", "INSERT INTO media_processing_steps (media_id, step, object_key, completed_at) VALUES (?,?,?,?)", ConsistencyLevel.LocalQuorum, true, mediaId, step, objectKey, DateTimeOffset.UtcNow);

    // ----- replication tracking
    public Task SetReplicationAsync(Guid mediaId, string key, string region, string status, int attempts) =>
        db.ExecuteAsync("media.replication", "INSERT INTO replication_status (media_id, object_key, target_region, status, attempts, updated_at) VALUES (?,?,?,?,?,?)", ConsistencyLevel.LocalQuorum, true, mediaId, key, region, status, attempts, DateTimeOffset.UtcNow);

    public async Task<IReadOnlyList<(string Key, string Region, string Status)>> GetReplicationAsync(Guid mediaId)
    {
        var rs = await db.ExecuteAsync("media.replication.get", "SELECT object_key, target_region, status FROM replication_status WHERE media_id=?", ConsistencyLevel.LocalQuorum, true, mediaId);
        return rs.Select(r => (r.GetValue<string>("object_key"), r.GetValue<string>("target_region"), r.Get<string>("status") ?? "")).ToList();
    }

    private static MediaRecord Map(Row r) => new(
        r.GetValue<Guid>("media_id"), r.GetValue<Guid>("owner_id"), Enum.TryParse<MediaKind>(r.Get<string>("kind"), out var k) ? k : MediaKind.Image,
        r.Get<string>("status") ?? "", r.Get<int>("progress"), r.Get<string>("content_type"), r.Get<long>("size_bytes"), r.Get<string>("sha256"),
        r.Get<int>("width"), r.Get<int>("height"), r.IsNull("duration_ms") ? null : r.GetValue<int>("duration_ms"),
        Json.Variants(r.Get<string>("variants_json")), r.Get<string>("moderation_state") ?? "NotReviewed", r.Get<string>("moderation_reason"),
        r.Get<string>("failure_reason"), r.Get<int>("attempts"),
        r.IsNull("created_at") ? DateTimeOffset.MinValue : r.GetValue<DateTimeOffset>("created_at"),
        r.IsNull("updated_at") ? DateTimeOffset.MinValue : r.GetValue<DateTimeOffset>("updated_at"));
}

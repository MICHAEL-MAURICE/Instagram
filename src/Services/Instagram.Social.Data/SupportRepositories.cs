using Cassandra;
using Instagram.BuildingBlocks.Cassandra;

namespace Instagram.Social.Data;

/// <summary>Durable repair tasks for denormalised writes that partially failed.</summary>
public sealed class ReconciliationRepository(CassandraSessionProvider db)
{
    public Task AddAsync(string kind, Guid targetId, string payload) =>
        db.ExecuteAsync("reconcile.add", "INSERT INTO reconciliation_tasks (kind, task_id, target_id, payload, attempts) VALUES (?,?,?,?,?)", ConsistencyLevel.LocalQuorum, true, kind, Buckets.NewTimeUuid(), targetId, payload, 0);

    public async Task<IReadOnlyList<(Guid TaskId, Guid TargetId, string Payload, int Attempts)>> ListAsync(string kind, int limit = 100)
    {
        var rs = await db.ExecuteAsync("reconcile.list", "SELECT task_id, target_id, payload, attempts FROM reconciliation_tasks WHERE kind=? LIMIT ?", ConsistencyLevel.LocalQuorum, true, kind, limit);
        return rs.Select(r => (r.GetValue<Guid>("task_id"), r.GetValue<Guid>("target_id"), r.Get<string>("payload") ?? "", r.Get<int>("attempts"))).ToList();
    }

    public Task CompleteAsync(string kind, Guid taskId) =>
        db.ExecuteAsync("reconcile.done", "DELETE FROM reconciliation_tasks WHERE kind=? AND task_id=?", ConsistencyLevel.LocalQuorum, true, kind, taskId);
}

/// <summary>Client-supplied Idempotency-Key -> result id, claimed with an LWT (first writer wins).</summary>
public sealed class IdempotencyRepository(CassandraSessionProvider db)
{
    /// <returns>(claimed, existingResultId)</returns>
    public async Task<(bool Claimed, Guid ResultId)> ClaimAsync(string scope, string key, Guid resultId)
    {
        var rs = await db.ExecuteAsync("idempotency.claim", "INSERT INTO idempotency_keys (scope, key, result_id, created_at) VALUES (?,?,?,?) IF NOT EXISTS",
            ConsistencyLevel.LocalQuorum, false, scope, key, resultId, DateTimeOffset.UtcNow);
        var row = rs.First();
        return row.GetValue<bool>("[applied]") ? (true, resultId) : (false, row.GetValue<Guid>("result_id"));
    }
}

public sealed class DeletionJobRepository(CassandraSessionProvider db)
{
    public Task CreateAsync(Guid jobId, string kind, Guid targetId, Guid ownerId) =>
        db.ExecuteAsync("deletion.create", "INSERT INTO deletion_jobs (job_id, kind, target_id, owner_id, status, created_at, updated_at) VALUES (?,?,?,?,?,?,?) IF NOT EXISTS",
            ConsistencyLevel.LocalQuorum, false, jobId, kind, targetId, ownerId, "Running", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    public async Task<IReadOnlySet<string>> GetStepsAsync(Guid jobId)
    {
        var rs = await db.ExecuteAsync("deletion.get", "SELECT steps_done FROM deletion_jobs WHERE job_id=?", ConsistencyLevel.LocalQuorum, true, jobId);
        var r = rs.FirstOrDefault();
        return r is null || r.IsNull("steps_done") ? new HashSet<string>() : r.GetValue<IEnumerable<string>>("steps_done").ToHashSet();
    }

    public Task MarkStepAsync(Guid jobId, string step) =>
        db.ExecuteAsync("deletion.step", "UPDATE deletion_jobs SET steps_done = steps_done + ?, updated_at=? WHERE job_id=?", ConsistencyLevel.LocalQuorum, true, new[] { step }, DateTimeOffset.UtcNow, jobId);

    public Task CompleteAsync(Guid jobId) =>
        db.ExecuteAsync("deletion.done", "UPDATE deletion_jobs SET status=?, updated_at=? WHERE job_id=?", ConsistencyLevel.LocalQuorum, true, "Completed", DateTimeOffset.UtcNow, jobId);

    public async Task<string?> GetStatusAsync(Guid jobId) =>
        (await db.ExecuteAsync("deletion.status", "SELECT status FROM deletion_jobs WHERE job_id=?", ConsistencyLevel.LocalQuorum, true, jobId)).FirstOrDefault()?.Get<string>("status");
}

public sealed class NotificationRepository(CassandraSessionProvider db)
{
    public Task AddAsync(Notification n) =>
        db.ExecuteAsync("notifications.add", "INSERT INTO notifications_by_user (user_id, bucket, notification_id, kind, actor_id, subject_id, body) VALUES (?,?,?,?,?,?,?)",
            ConsistencyLevel.LocalQuorum, true, n.UserId, Buckets.Time(n.CreatedAt, Buckets.NotificationDays), n.NotificationId, n.Kind, n.ActorId, n.SubjectId, n.Body);

    public async Task<IReadOnlyList<Notification>> ListAsync(Guid user, int limit = 50)
    {
        var bucket = Buckets.Time(DateTimeOffset.UtcNow, Buckets.NotificationDays);
        var result = new List<Notification>();
        for (var b = bucket; b > bucket - 3 && result.Count < limit; b--)
        {
            var rs = await db.ExecuteAsync("notifications.list", "SELECT notification_id, kind, actor_id, subject_id, body FROM notifications_by_user WHERE user_id=? AND bucket=? LIMIT ?", ConsistencyLevel.LocalOne, true, user, b, limit - result.Count);
            result.AddRange(rs.Select(r => new Notification(r.GetValue<Guid>("notification_id"), user, r.Get<string>("kind") ?? "",
                r.IsNull("actor_id") ? null : r.GetValue<Guid>("actor_id"), r.IsNull("subject_id") ? null : r.GetValue<Guid>("subject_id"),
                r.Get<string>("body") ?? "", Buckets.TimeOf(r.GetValue<Guid>("notification_id")))));
        }
        return result;
    }
}

/// <summary>Stories (extension to the source design): 24h native TTL, pulled per followee at read time.</summary>
public sealed class StoryRepository(CassandraSessionProvider db)
{
    public Task AddAsync(Story s) =>
        db.ExecuteAsync("stories.add", "INSERT INTO stories_by_author (author_id, story_id, media_id, media_json, created_at) VALUES (?,?,?,?,?)",
            ConsistencyLevel.LocalQuorum, true, s.AuthorId, s.StoryId, s.MediaId, Json.Serialize(s.Media), s.CreatedAt);

    public async Task<IReadOnlyList<Story>> ListAsync(Guid author, int limit = 30)
    {
        var rs = await db.ExecuteAsync("stories.list", "SELECT story_id, media_id, media_json, created_at FROM stories_by_author WHERE author_id=? LIMIT ?", ConsistencyLevel.LocalOne, true, author, limit);
        return rs.Select(r => new Story(r.GetValue<Guid>("story_id"), author, r.GetValue<Guid>("media_id"), Json.Media(r.Get<string>("media_json")), r.GetValue<DateTimeOffset>("created_at"))).ToList();
    }
}

/// <summary>Direct messages (extension): deterministic conversation id per user pair, 30-day buckets.</summary>
public sealed class MessageRepository(CassandraSessionProvider db, CassandraOutbox outbox)
{
    public static Guid ConversationId(Guid a, Guid b)
    {
        var (x, y) = a.CompareTo(b) < 0 ? (a, b) : (b, a);
        Span<byte> buf = stackalloc byte[32];
        x.TryWriteBytes(buf[..16]); y.TryWriteBytes(buf[16..]);
        var hash = System.Security.Cryptography.SHA256.HashData(buf);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50); // version 5-style
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }

    public async Task<DirectMessage> SendAsync(Guid sender, Guid recipient, string body, Guid? messageId = null)
    {
        var conv = ConversationId(sender, recipient);
        var id = messageId ?? Buckets.NewTimeUuid();
        var at = Buckets.TimeOf(id);
        var preview = body.Length > 60 ? body[..60] : body;
        var convStmt = await db.PrepareAsync("INSERT INTO conversations_by_user (user_id, conversation_id, other_user_id, last_message_at, last_preview) VALUES (?,?,?,?,?)");
        // Message rows + both inbox rows + DirectMessageSent event: one logged batch.
        await outbox.ExecuteAtomicAsync("dm.send",
        [
            (await db.PrepareAsync("INSERT INTO messages_by_conversation (conversation_id, bucket, message_id, sender_id, body) VALUES (?,?,?,?,?)")).Bind(conv, Buckets.Time(at, Buckets.MessageDays), id, sender, body),
            convStmt.Bind(sender, conv, recipient, at, preview),
            convStmt.Bind(recipient, conv, sender, at, preview)
        ], new Instagram.Contracts.DirectMessageSent(conv, id, sender, recipient, preview, at));
        return new DirectMessage(id, conv, sender, body, at);
    }

    public async Task<IReadOnlyList<Conversation>> ListConversationsAsync(Guid user, int limit = 50)
    {
        var rs = await db.ExecuteAsync("dm.conversations", "SELECT conversation_id, other_user_id, last_message_at, last_preview FROM conversations_by_user WHERE user_id=? LIMIT ?", ConsistencyLevel.LocalQuorum, true, user, limit);
        return rs.Select(r => new Conversation(r.GetValue<Guid>("conversation_id"), user, r.GetValue<Guid>("other_user_id"), r.GetValue<DateTimeOffset>("last_message_at"), r.Get<string>("last_preview") ?? ""))
            .OrderByDescending(c => c.LastMessageAt).ToList();
    }

    public async Task<bool> IsParticipantAsync(Guid user, Guid conversationId) =>
        (await db.ExecuteAsync("dm.participant", "SELECT other_user_id FROM conversations_by_user WHERE user_id=? AND conversation_id=?", ConsistencyLevel.LocalQuorum, true, user, conversationId)).Any();

    public async Task<IReadOnlyList<DirectMessage>> ListMessagesAsync(Guid conversationId, Guid? before, int limit = 50)
    {
        var start = before is { } b ? Buckets.Time(b, Buckets.MessageDays) : Buckets.Time(DateTimeOffset.UtcNow, Buckets.MessageDays);
        var result = new List<DirectMessage>();
        for (var bucket = start; bucket > start - 6 && result.Count < limit; bucket--)
        {
            RowSet rs = before is { } c && bucket == start
                ? await db.ExecuteAsync("dm.messages", "SELECT message_id, sender_id, body FROM messages_by_conversation WHERE conversation_id=? AND bucket=? AND message_id < ? LIMIT ?", ConsistencyLevel.LocalQuorum, true, conversationId, bucket, c, limit - result.Count)
                : await db.ExecuteAsync("dm.messages", "SELECT message_id, sender_id, body FROM messages_by_conversation WHERE conversation_id=? AND bucket=? LIMIT ?", ConsistencyLevel.LocalQuorum, true, conversationId, bucket, limit - result.Count);
            result.AddRange(rs.Select(r => new DirectMessage(r.GetValue<Guid>("message_id"), conversationId, r.GetValue<Guid>("sender_id"), r.Get<string>("body") ?? "", Buckets.TimeOf(r.GetValue<Guid>("message_id")))));
        }
        return result;
    }
}

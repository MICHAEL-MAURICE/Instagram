namespace Instagram.Contracts;

public enum MediaKind { Image = 1, Video = 2 }

// ---------------- Identity ----------------
[EventType("user.registered")]
public sealed record UserRegistered(Guid UserId, string Username, string DisplayName, DateTimeOffset RegisteredAt) : IIntegrationEvent;

// ---------------- Upload / Media ----------------
[EventType("upload.completed")]
public sealed record UploadCompleted(Guid SessionId, Guid MediaId, Guid OwnerId, MediaKind Kind, string ContentType, long SizeBytes, string Sha256) : IIntegrationEvent;

/// <summary>Command-style event consumed by media workers. Object key points into the quarantine bucket.</summary>
[EventType("media.processing-requested")]
public sealed record MediaProcessingRequested(
    Guid MediaId, Guid OwnerId, MediaKind Kind, string ContentType, string QuarantineKey,
    long SizeBytes, string Sha256, string FileName, int Attempt = 1) : IIntegrationEvent;

public sealed record MediaVariant(string Name, string Key, string ContentType, int Width, int Height, long SizeBytes);

[EventType("media.processing-completed")]
public sealed record MediaProcessingCompleted(Guid MediaId, Guid OwnerId, MediaKind Kind, IReadOnlyList<MediaVariant> Variants, int Width, int Height, int? DurationMs) : IIntegrationEvent;

[EventType("media.processing-failed")]
public sealed record MediaProcessingFailed(Guid MediaId, Guid OwnerId, string Reason, bool Permanent) : IIntegrationEvent;

[EventType("media.flagged")]
public sealed record MediaFlagged(Guid MediaId, Guid OwnerId, string Provider, string Reason, double Score) : IIntegrationEvent;

[EventType("media.deletion-requested")]
public sealed record MediaDeletionRequested(Guid MediaId, Guid OwnerId, string Reason) : IIntegrationEvent;

[EventType("media.rewarm-requested")]
public sealed record MediaRewarmRequested(Guid PostId, IReadOnlyList<Guid> MediaIds, string Reason) : IIntegrationEvent;

// ---------------- Posts / Feed ----------------
[EventType("post.published")]
public sealed record PostPublished(Guid PostId, Guid AuthorId, DateTimeOffset CreatedAt, CelebrityState AuthorState, bool AuthorIsPrivate) : IIntegrationEvent;

/// <summary>
/// Celebrity lifecycle. Promoting/Demoting are overlap states in which BOTH write fan-out and
/// read-time merge happen, so no post is invisible while feed instances refresh their view.
/// </summary>
public enum CelebrityState { Regular = 0, Promoting = 1, Celebrity = 2, Demoting = 3 }

public static class CelebrityStates
{
    /// <summary>Followers' feeds receive pushed entries.</summary>
    public static bool FansOut(this CelebrityState s) => s != CelebrityState.Celebrity;
    /// <summary>Readers merge this author's recent posts at read time.</summary>
    public static bool IsPulled(this CelebrityState s) => s != CelebrityState.Regular;
}

[EventType("post.deleted")]
public sealed record PostDeleted(Guid PostId, Guid AuthorId, IReadOnlyList<Guid> MediaIds, DateTimeOffset DeletedAt) : IIntegrationEvent;

/// <summary>
/// One bounded unit of fan-out work: insert <see cref="PostId"/> into the feeds of <see cref="FollowerIds"/>.
/// BatchKey is deterministic (post + bucket + page) so redelivery is harmless.
/// </summary>
[EventType("feed.fanout-requested")]
public sealed record FanOutRequested(Guid PostId, Guid AuthorId, DateTimeOffset CreatedAt, string BatchKey, IReadOnlyList<Guid> FollowerIds) : IIntegrationEvent;

[EventType("feed.fanout-batch-completed")]
public sealed record FanOutBatchCompleted(Guid PostId, string BatchKey, int Inserted, double DurationMs) : IIntegrationEvent;

/// <summary>Backfill a user's recent posts into one follower's feed (new follow, celebrity demotion).</summary>
[EventType("feed.backfill-requested")]
public sealed record FeedBackfillRequested(Guid ViewerId, Guid AuthorId, int MaxPosts) : IIntegrationEvent;

// ---------------- Graph ----------------
[EventType("graph.user-followed")]
public sealed record UserFollowed(Guid FollowerId, Guid FolloweeId, DateTimeOffset At) : IIntegrationEvent;

[EventType("graph.user-unfollowed")]
public sealed record UserUnfollowed(Guid FollowerId, Guid FolloweeId, DateTimeOffset At) : IIntegrationEvent;

[EventType("graph.user-blocked")]
public sealed record UserBlocked(Guid BlockerId, Guid BlockedId, DateTimeOffset At) : IIntegrationEvent;

[EventType("graph.celebrity-status-changed")]
public sealed record CelebrityStatusChanged(Guid UserId, CelebrityState From, CelebrityState To, long FollowerCount, string Reason) : IIntegrationEvent;

// ---------------- Engagement ----------------
[EventType("engagement.post-liked")]
public sealed record PostLiked(Guid PostId, Guid PostAuthorId, Guid UserId, DateTimeOffset At) : IIntegrationEvent;

[EventType("engagement.post-unliked")]
public sealed record PostUnliked(Guid PostId, Guid PostAuthorId, Guid UserId, DateTimeOffset At) : IIntegrationEvent;

[EventType("engagement.comment-created")]
public sealed record CommentCreated(Guid PostId, Guid PostAuthorId, Guid CommentId, Guid AuthorId, string Preview, DateTimeOffset At) : IIntegrationEvent;

// ---------------- Notifications / Messaging ----------------
[EventType("notification.requested")]
public sealed record NotificationRequested(Guid RecipientId, string Kind, Guid? ActorId, Guid? SubjectId, string Text) : IIntegrationEvent;

[EventType("dm.message-sent")]
public sealed record DirectMessageSent(Guid ConversationId, Guid MessageId, Guid SenderId, Guid RecipientId, string Preview, DateTimeOffset At) : IIntegrationEvent;

[EventType("story.published")]
public sealed record StoryPublished(Guid StoryId, Guid AuthorId, Guid MediaId, DateTimeOffset ExpiresAt) : IIntegrationEvent;

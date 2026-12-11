using Instagram.Contracts;

namespace Instagram.Social.Data;

public sealed record UserProfile(
    Guid UserId, string Username, string DisplayName, string? Bio, Guid? AvatarMediaId, bool IsPrivate,
    CelebrityState CelebrityState, DateTimeOffset CelebrityStateSince, int FollowerBuckets, DateTimeOffset CreatedAt);

public sealed record UserCounts(long Followers, long Following, long Posts);

public sealed record StoredMedia(Guid MediaId, MediaKind Kind, int Width, int Height, int? DurationMs, IReadOnlyList<MediaVariant> Variants);

public static class PostStatus
{
    public const string PendingMedia = "PendingMedia";
    public const string Published = "Published";
    public const string Deleted = "Deleted";
    public const string Moderated = "Moderated";
    public const string Failed = "Failed";
}

public sealed record Post(
    Guid PostId, Guid AuthorId, string? Caption, IReadOnlyList<Guid> MediaIds, IReadOnlyList<StoredMedia> Media,
    string Status, bool AuthorPrivate, DateTimeOffset CreatedAt);

public static class MediaStatus
{
    public const string Queued = "Queued";
    public const string Processing = "Processing";
    public const string Ready = "Ready";
    public const string Failed = "Failed";
    public const string Flagged = "Flagged";
    public const string Deleted = "Deleted";
}

public sealed record MediaRecord(
    Guid MediaId, Guid OwnerId, MediaKind Kind, string Status, int Progress, string? ContentType, long SizeBytes, string? Sha256,
    int Width, int Height, int? DurationMs, IReadOnlyList<MediaVariant> Variants, string ModerationState, string? ModerationReason,
    string? FailureReason, int Attempts, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record FeedEntry(Guid PostId, Guid AuthorId);

public sealed record Comment(Guid CommentId, Guid PostId, Guid AuthorId, string AuthorUsername, string Body, DateTimeOffset CreatedAt);

public sealed record Notification(Guid NotificationId, Guid UserId, string Kind, Guid? ActorId, Guid? SubjectId, string Body, DateTimeOffset CreatedAt);

public sealed record Story(Guid StoryId, Guid AuthorId, Guid MediaId, IReadOnlyList<StoredMedia> Media, DateTimeOffset CreatedAt);

public sealed record Conversation(Guid ConversationId, Guid UserId, Guid OtherUserId, DateTimeOffset LastMessageAt, string LastPreview);

public sealed record DirectMessage(Guid MessageId, Guid ConversationId, Guid SenderId, string Body, DateTimeOffset SentAt);

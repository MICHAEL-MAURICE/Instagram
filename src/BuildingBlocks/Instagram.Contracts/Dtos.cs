namespace Instagram.Contracts;

public sealed record MediaRefDto(Guid MediaId, MediaKind Kind, int Width, int Height, int? DurationMs, IReadOnlyDictionary<string, string> Urls);

public sealed record PostDto(
    Guid PostId, Guid AuthorId, string AuthorUsername, string? Caption, DateTimeOffset CreatedAt,
    IReadOnlyList<MediaRefDto> Media, long LikeCount, long CommentCount, bool LikedByViewer, string Status);

public sealed record FeedItemDto(PostDto Post, double Score, string Source);

public sealed record FeedPageDto(
    IReadOnlyList<FeedItemDto> Items, string? NextCursor, FeedDiagnosticsDto Diagnostics);

public sealed record FeedDiagnosticsDto(
    string Strategy, string Ranking, bool RankingFallback, int PushCandidates, int PullCandidates,
    int Filtered, double TotalMs, double CandidateMs, double CelebrityMergeMs, double HydrateMs, double RankMs,
    bool CacheHit, bool Degraded, IReadOnlyList<string> Notes);

public sealed record ProfileDto(Guid UserId, string Username, string DisplayName, string? Bio, bool IsPrivate,
    string CelebrityState, long Followers, long Following, long Posts, bool? ViewerFollows, bool? FollowRequested);

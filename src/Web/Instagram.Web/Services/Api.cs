using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Instagram.Contracts;

namespace Instagram.Web.Services;

public sealed class ApiException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

public sealed record AuthResponse(string AccessToken, DateTimeOffset ExpiresAt, Guid UserId, string Username, string DisplayName);
public sealed record InitiateResponse(Guid SessionId, Guid MediaId, int ChunkSize, int TotalChunks, DateTimeOffset ExpiresAt, int MaxParallelChunks);
public sealed record UploadStatus(Guid SessionId, Guid MediaId, string Status, int TotalChunks, int ReceivedChunks, long BytesReceived, long TotalSize,
    List<int[]> MissingRanges, DateTimeOffset ExpiresAt, string? FailureReason);
public sealed record MediaStatus(Guid MediaId, string Status, int Progress, string Kind, int Width, int Height, int? DurationMs,
    string? ModerationState, string? FailureReason, int Attempts, Dictionary<string, string>? Urls);
public sealed record CommentDto(Guid CommentId, Guid PostId, Guid AuthorId, string? AuthorUsername, string Body, DateTimeOffset CreatedAt);
public sealed record ConversationDto(Guid ConversationId, Guid OtherUserId, string? OtherUsername, DateTimeOffset LastMessageAt, string? LastPreview);
public sealed record MessageDto(Guid MessageId, Guid ConversationId, Guid SenderId, string Body, DateTimeOffset SentAt);
public sealed record NotificationDto(Guid NotificationId, string Kind, Guid? ActorId, Guid? SubjectId, string Body, DateTimeOffset CreatedAt);
public sealed record StoryMedia(Guid MediaId, MediaKind Kind, int Width, int Height, int? DurationMs, Dictionary<string, string> Urls);
public sealed record StoryItem(Guid StoryId, DateTimeOffset CreatedAt, List<StoryMedia> Media);
public sealed record StoryTrayEntry(Guid AuthorId, string Username, List<StoryItem> Stories);
public sealed record UserRef(Guid UserId, string? Username);
public sealed record UserPage(List<UserRef> Items, string? NextCursor);
public sealed record Paged<T>(List<T> Items, string? NextCursor);
public sealed record FollowRequestDto(Guid RequesterId, string? Username, DateTimeOffset At);

/// <summary>Typed client for the gateway. All calls carry the bearer token and a fresh correlation id.</summary>
public sealed class Api(HttpClient http, Session session)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    public HttpClient Http => http;

    private HttpRequestMessage Req(HttpMethod method, string url, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (session.Current is { } s) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.AccessToken);
        req.Headers.Add("X-Correlation-Id", Guid.NewGuid().ToString("N"));
        if (body is not null) req.Content = JsonContent.Create(body, options: Json);
        return req;
    }

    public async Task<T> SendAsync<T>(HttpMethod method, string url, object? body = null, Action<HttpRequestMessage>? configure = null, CancellationToken ct = default)
    {
        using var req = Req(method, url, body);
        configure?.Invoke(req);
        using var resp = await http.SendAsync(req, ct);
        await EnsureAsync(resp);
        if (typeof(T) == typeof(bool)) return (T)(object)true;
        return (await resp.Content.ReadFromJsonAsync<T>(Json, ct))!;
    }

    public async Task SendAsync(HttpMethod method, string url, object? body = null, CancellationToken ct = default)
    {
        using var req = Req(method, url, body);
        using var resp = await http.SendAsync(req, ct);
        await EnsureAsync(resp);
    }

    public async Task<HttpResponseMessage> RawAsync(HttpRequestMessage req, CancellationToken ct)
    {
        if (session.Current is { } s) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.AccessToken);
        return await http.SendAsync(req, ct);
    }

    private static async Task EnsureAsync(HttpResponseMessage resp)
    {
        if (resp.IsSuccessStatusCode) return;
        var text = await resp.Content.ReadAsStringAsync();
        string message = text;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String) message = d.GetString()!;
            else if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) message = e.GetString()!;
            else if (doc.RootElement.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String) message = t.GetString()!;
        }
        catch { }
        if (resp.StatusCode == HttpStatusCode.TooManyRequests) message = "Rate limited — slow down and retry.";
        throw new ApiException(resp.StatusCode, string.IsNullOrWhiteSpace(message) ? resp.ReasonPhrase ?? "request failed" : message);
    }

    // ---- auth
    public Task<AuthResponse> RegisterAsync(string username, string email, string password, string? displayName) =>
        SendAsync<AuthResponse>(HttpMethod.Post, "api/auth/register", new { username, email, password, displayName });
    public Task<AuthResponse> LoginAsync(string username, string password) =>
        SendAsync<AuthResponse>(HttpMethod.Post, "api/auth/login", new { username, password });

    // ---- profiles & graph
    public Task<ProfileDto> ProfileAsync(string idOrUsername) => SendAsync<ProfileDto>(HttpMethod.Get, $"api/users/{Uri.EscapeDataString(idOrUsername)}");
    public Task UpdateProfileAsync(string? displayName, string? bio, bool? isPrivate) => SendAsync(HttpMethod.Put, "api/users/me", new { displayName, bio, isPrivate });
    public Task FollowAsync(Guid id) => SendAsync(HttpMethod.Post, $"api/users/{id}/follow");
    public Task UnfollowAsync(Guid id) => SendAsync(HttpMethod.Delete, $"api/users/{id}/follow");
    public Task BlockAsync(Guid id) => SendAsync(HttpMethod.Post, $"api/users/{id}/block");
    public Task<List<FollowRequestDto>> FollowRequestsAsync() => SendAsync<List<FollowRequestDto>>(HttpMethod.Get, "api/users/me/follow-requests");
    public Task ApproveFollowAsync(Guid id) => SendAsync(HttpMethod.Post, $"api/users/me/follow-requests/{id}/approve");
    public Task<UserPage> FollowersAsync(Guid id, string? cursor) => SendAsync<UserPage>(HttpMethod.Get, $"api/users/{id}/followers" + (cursor is null ? "" : $"?cursor={Uri.EscapeDataString(cursor)}"));

    // ---- posts, feed, engagement
    public Task<FeedPageDto> FeedAsync(string? cursor) => SendAsync<FeedPageDto>(HttpMethod.Get, "api/feed" + (cursor is null ? "" : $"?cursor={Uri.EscapeDataString(cursor)}"));
    public Task<Paged<PostDto>> UserPostsAsync(Guid id) => SendAsync<Paged<PostDto>>(HttpMethod.Get, $"api/users/{id}/posts");
    public Task<PostDto> CreatePostAsync(IReadOnlyList<Guid> mediaIds, string? caption, string idempotencyKey) =>
        SendAsync<PostDto>(HttpMethod.Post, "api/posts", new { mediaIds, caption }, r => r.Headers.Add("Idempotency-Key", idempotencyKey));
    public Task DeletePostAsync(Guid id) => SendAsync(HttpMethod.Delete, $"api/posts/{id}");
    public Task LikeAsync(Guid id) => SendAsync(HttpMethod.Post, $"api/posts/{id}/likes");
    public Task UnlikeAsync(Guid id) => SendAsync(HttpMethod.Delete, $"api/posts/{id}/likes");
    public Task<Paged<CommentDto>> CommentsAsync(Guid id) => SendAsync<Paged<CommentDto>>(HttpMethod.Get, $"api/posts/{id}/comments");
    public Task<CommentDto> CommentAsync(Guid id, string body) =>
        SendAsync<CommentDto>(HttpMethod.Post, $"api/posts/{id}/comments", new { body }, r => r.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N")));
    public Task<MediaStatus> MediaAsync(Guid id) => SendAsync<MediaStatus>(HttpMethod.Get, $"api/media/{id}");

    // ---- stories, messages, notifications
    public Task CreateStoryAsync(Guid mediaId) => SendAsync(HttpMethod.Post, "api/stories", new { mediaId });
    public Task<List<StoryTrayEntry>> StoryTrayAsync() => SendAsync<List<StoryTrayEntry>>(HttpMethod.Get, "api/stories/tray");
    public Task<MessageDto> SendMessageAsync(Guid recipientId, string body) => SendAsync<MessageDto>(HttpMethod.Post, "api/messages", new { recipientId, body });
    public Task<List<ConversationDto>> ConversationsAsync() => SendAsync<List<ConversationDto>>(HttpMethod.Get, "api/conversations");
    public Task<List<MessageDto>> MessagesAsync(Guid conversationId) => SendAsync<List<MessageDto>>(HttpMethod.Get, $"api/conversations/{conversationId}/messages");
    public Task<List<NotificationDto>> NotificationsAsync() => SendAsync<List<NotificationDto>>(HttpMethod.Get, "api/notifications");

    // ---- operations (admin)
    public Task<JsonElement> OpsSummaryAsync() => SendAsync<JsonElement>(HttpMethod.Get, "api/ops/summary");
    public Task<JsonElement> FeedConfigAsync() => SendAsync<JsonElement>(HttpMethod.Get, "api/feed/admin/config");
    public Task SetFeedConfigAsync(string? strategy, string? visibility, bool? rankingEnabled) =>
        SendAsync(HttpMethod.Put, "api/feed/admin/config", new { strategy, visibility, rankingEnabled });
    public Task<JsonElement> ReplayDlqAsync(string queue) => SendAsync<JsonElement>(HttpMethod.Post, $"api/ops/dlq/{Uri.EscapeDataString(queue)}/replay");
    public Task<JsonElement> ReconcileAsync() => SendAsync<JsonElement>(HttpMethod.Post, "api/ops/reconcile");
    public Task<JsonElement> ModerationQueueAsync() => SendAsync<JsonElement>(HttpMethod.Get, "api/admin/moderation");
    public Task ModerateAsync(Guid mediaId, string decision) => SendAsync(HttpMethod.Post, $"api/admin/moderation/{mediaId}/{decision}");
}

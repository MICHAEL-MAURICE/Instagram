using System.Security.Claims;
using Cassandra;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Security;
using Instagram.Contracts;
using Instagram.Social.Data;
using StackExchange.Redis;

namespace Instagram.Social.Api;

public sealed record UpdateProfileRequest(string? DisplayName, string? Bio, bool? IsPrivate, Guid? AvatarMediaId);
public sealed record CreatePostRequest(IReadOnlyList<Guid> MediaIds, string? Caption);
public sealed record CommentRequest(string Body);
public sealed record StoryRequest(Guid MediaId);
public sealed record MessageRequest(Guid RecipientId, string Body);

public static class Endpoints
{
    private const int MaxCaption = 2200;

    public static void MapSocial(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        // ---------------------------------------------------------------- profiles
        api.MapGet("/users/me", async (ClaimsPrincipal p, UserRepository users) =>
            await ProfileAsync(p.GetUserId(), p.GetUserId(), users, null) is { } dto ? Results.Ok(dto) : Results.NotFound());

        api.MapGet("/users/{idOrUsername}", async (string idOrUsername, ClaimsPrincipal p, UserRepository users, GraphRepository graph) =>
        {
            var id = Guid.TryParse(idOrUsername, out var g) ? g : await users.GetIdByUsernameAsync(idOrUsername);
            if (id is null) return Results.NotFound();
            var viewer = p.GetUserId();
            if (id != viewer && await graph.IsBlockedEitherWayAsync(viewer, id.Value)) return Results.NotFound();
            return await ProfileAsync(id.Value, viewer, users, graph) is { } dto ? Results.Ok(dto) : Results.NotFound();
        });

        api.MapPut("/users/me", async (UpdateProfileRequest req, ClaimsPrincipal p, UserRepository users, MediaRepository media, TieredCache cache) =>
        {
            var me = p.GetUserId();
            var profile = await users.GetAsync(me);
            if (profile is null) return Results.NotFound();
            if (req.DisplayName is { Length: > 64 } || req.Bio is { Length: > 300 }) return Results.BadRequest(new { error = "displayName <= 64, bio <= 300" });
            await users.UpdateProfileAsync(me, req.DisplayName ?? profile.DisplayName, req.Bio ?? profile.Bio, req.IsPrivate ?? profile.IsPrivate);
            if (req.AvatarMediaId is { } avatar)
            {
                var m = await media.GetAsync(avatar);
                if (m is null || m.OwnerId != me || m.Status != MediaStatus.Ready) return Results.BadRequest(new { error = "avatar media must be your own Ready image" });
                await users.SetAvatarAsync(me, avatar);
            }
            // Privacy changes must not be hidden by a stale profile cache.
            await cache.InvalidateAsync(PostViewBuilder.ProfileKey(me));
            return Results.NoContent();
        });

        // ---------------------------------------------------------------- graph
        api.MapPost("/users/{id:guid}/follow", async (Guid id, ClaimsPrincipal p, UserRepository users, GraphRepository graph, TieredCache cache) =>
        {
            var me = p.GetUserId();
            if (id == me) return Results.BadRequest(new { error = "cannot follow yourself" });
            var target = await users.GetAsync(id);
            if (target is null || await graph.IsBlockedEitherWayAsync(me, id)) return Results.NotFound();
            if (await graph.IsFollowingAsync(me, id)) return Results.Ok(new { status = "following" });
            if ((await graph.GetFollowingAsync(me, GraphRepository.MaxFollowing + 1)).Count >= GraphRepository.MaxFollowing)
                return Results.Problem("follow limit reached", statusCode: 409);
            if (target.IsPrivate)
            {
                await graph.RequestFollowAsync(me, id);
                return Results.Accepted(value: new { status = "requested" });
            }
            if (await graph.FollowAsync(me, id, target.FollowerBuckets))
            {
                await users.IncrementAsync(id, "followers", 1);
                await users.IncrementAsync(me, "following", 1);
                await cache.InvalidateAsync($"following:{me:N}");
            }
            return Results.Ok(new { status = "following" });
        });

        api.MapDelete("/users/{id:guid}/follow", async (Guid id, ClaimsPrincipal p, UserRepository users, GraphRepository graph, TieredCache cache) =>
        {
            var me = p.GetUserId();
            if (await graph.UnfollowAsync(me, id))
            {
                await users.IncrementAsync(id, "followers", -1);
                await users.IncrementAsync(me, "following", -1);
                await cache.InvalidateAsync($"following:{me:N}");
            }
            await graph.DeleteRequestAsync(me, id);
            return Results.NoContent();
        });

        api.MapGet("/users/me/follow-requests", async (ClaimsPrincipal p, GraphRepository graph, UserRepository users) =>
        {
            var reqs = await graph.ListRequestsAsync(p.GetUserId());
            var profiles = await users.GetManyAsync(reqs.Select(r => r.RequesterId));
            return Results.Ok(reqs.Select(r => new { r.RequesterId, username = profiles.GetValueOrDefault(r.RequesterId)?.Username, r.At }));
        });

        api.MapPost("/users/me/follow-requests/{requesterId:guid}/approve", async (Guid requesterId, ClaimsPrincipal p, GraphRepository graph, UserRepository users, TieredCache cache) =>
        {
            var me = p.GetUserId();
            if (!await graph.HasRequestAsync(requesterId, me)) return Results.NotFound();
            var profile = await users.GetAsync(me);
            if (await graph.FollowAsync(requesterId, me, profile!.FollowerBuckets))
            {
                await users.IncrementAsync(me, "followers", 1);
                await users.IncrementAsync(requesterId, "following", 1);
                await cache.InvalidateAsync($"following:{requesterId:N}");
            }
            return Results.NoContent();
        });

        api.MapPost("/users/me/follow-requests/{requesterId:guid}/reject", async (Guid requesterId, ClaimsPrincipal p, GraphRepository graph) =>
        {
            await graph.DeleteRequestAsync(requesterId, p.GetUserId());
            return Results.NoContent();
        });

        api.MapGet("/users/{id:guid}/followers", async (Guid id, string? cursor, ClaimsPrincipal p, UserRepository users, GraphRepository graph) =>
        {
            var viewer = p.GetUserId();
            var target = await users.GetAsync(id);
            if (target is null) return Results.NotFound();
            if (!await CanViewAsync(viewer, target, graph)) return Results.Forbid();
            // cursor = "bucket:base64(pagingState)"
            var bucket = 0; byte[]? state = null;
            if (cursor is not null)
            {
                var parts = cursor.Split(':', 2);
                if (parts.Length != 2 || !int.TryParse(parts[0], out bucket) || bucket < 0 || bucket >= target.FollowerBuckets) return Results.BadRequest();
                state = parts[1].Length == 0 ? null : Convert.FromBase64String(Uri.UnescapeDataString(parts[1]));
            }
            var (ids, next) = await graph.PageFollowersAsync(id, bucket, state, 50);
            string? nextCursor = next is not null ? $"{bucket}:{Uri.EscapeDataString(Convert.ToBase64String(next))}" : bucket + 1 < target.FollowerBuckets ? $"{bucket + 1}:" : null;
            var profiles = await users.GetManyAsync(ids);
            return Results.Ok(new { items = ids.Select(f => new { userId = f, username = profiles.GetValueOrDefault(f)?.Username }), nextCursor });
        });

        api.MapGet("/users/{id:guid}/following", async (Guid id, ClaimsPrincipal p, UserRepository users, GraphRepository graph) =>
        {
            var viewer = p.GetUserId();
            var target = await users.GetAsync(id);
            if (target is null) return Results.NotFound();
            if (!await CanViewAsync(viewer, target, graph)) return Results.Forbid();
            var ids = await graph.GetFollowingAsync(id, 200);
            var profiles = await users.GetManyAsync(ids);
            return Results.Ok(ids.Select(f => new { userId = f, username = profiles.GetValueOrDefault(f)?.Username }));
        });

        api.MapPost("/users/{id:guid}/block", async (Guid id, ClaimsPrincipal p, GraphRepository graph, TieredCache cache, FeedCache feeds) =>
        {
            var me = p.GetUserId();
            if (id == me) return Results.BadRequest();
            await graph.BlockAsync(me, id);
            await cache.InvalidateAsync($"following:{me:N}");
            await cache.InvalidateAsync($"following:{id:N}");
            await feeds.InvalidateAsync(me);
            await feeds.InvalidateAsync(id);
            return Results.NoContent();
        });

        api.MapDelete("/users/{id:guid}/block", async (Guid id, ClaimsPrincipal p, GraphRepository graph) =>
        {
            await graph.UnblockAsync(p.GetUserId(), id);
            return Results.NoContent();
        });

        // ---------------------------------------------------------------- posts
        api.MapPost("/posts", async (CreatePostRequest req, HttpRequest http, ClaimsPrincipal p, UserRepository users, PostRepository posts,
            MediaRepository media, IdempotencyRepository idem, PostPublisher publisher) =>
        {
            var me = p.GetUserId();
            if (req.MediaIds is null || req.MediaIds.Count is 0 or > 10) return Results.BadRequest(new { error = "1-10 mediaIds required" });
            if (req.Caption is { Length: > MaxCaption }) return Results.BadRequest(new { error = $"caption max {MaxCaption} chars" });
            if (req.MediaIds.Distinct().Count() != req.MediaIds.Count) return Results.BadRequest(new { error = "duplicate media" });
            var records = await media.GetManyAsync(req.MediaIds);
            if (records.Count != req.MediaIds.Count) return Results.Problem("media not registered yet; retry shortly", statusCode: 409);
            if (records.Values.Any(m => m.OwnerId != me)) return Results.NotFound(); // do not reveal others' media
            if (records.Values.Any(m => m.Status is MediaStatus.Failed or MediaStatus.Deleted)) return Results.UnprocessableEntity(new { error = "media failed processing" });

            var postId = Buckets.NewTimeUuid();
            var key = http.Headers["Idempotency-Key"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(key))
            {
                if (key.Length > 128) return Results.BadRequest(new { error = "Idempotency-Key too long" });
                var (claimed, existing) = await idem.ClaimAsync($"post:{me:N}", key, postId);
                if (!claimed)
                {
                    var prior = await posts.GetAsync(existing);
                    return Results.Ok(new { postId = existing, status = prior?.Status ?? PostStatus.PendingMedia, replayed = true });
                }
            }
            var profile = await users.GetAsync(me) ?? throw new InvalidOperationException("profile missing");
            var post = new Post(postId, me, req.Caption, req.MediaIds, [], PostStatus.PendingMedia, profile.IsPrivate, Buckets.TimeOf(postId));
            await posts.CreatePendingAsync(post);
            var status = await publisher.TryPublishAsync(postId);
            return status == PostStatus.Published ? Results.Created($"/api/posts/{postId}", new { postId, status }) : Results.Accepted($"/api/posts/{postId}", new { postId, status });
        });

        api.MapGet("/posts/{id:guid}", async (Guid id, ClaimsPrincipal p, PostRepository posts, UserRepository users, GraphRepository graph, PostViewBuilder views) =>
        {
            var viewer = p.GetUserId();
            var post = await posts.GetAsync(id);
            if (post is null) return Results.NotFound();
            if (post.AuthorId != viewer)
            {
                if (post.Status != PostStatus.Published) return Results.NotFound();
                var author = await users.GetAsync(post.AuthorId);
                if (author is null || !await CanViewAsync(viewer, author, graph)) return Results.NotFound();
            }
            return Results.Ok((await views.BuildAsync([post], viewer))[0]);
        });

        api.MapDelete("/posts/{id:guid}", async (Guid id, ClaimsPrincipal p, PostRepository posts, TieredCache cache, ILogger<Program> log) =>
        {
            var me = p.GetUserId();
            var post = await posts.GetAsync(id);
            if (post is null || post.Status == PostStatus.Deleted) return Results.NoContent();
            if (post.AuthorId != me && !p.IsInRole("admin")) return Results.NotFound();
            // 1) durable tombstone at LOCAL_QUORUM (feed reads check status) 2) evict caches 3) async cleanup via PostDeleted.
            await posts.DeleteAsync(post);
            await cache.InvalidateAsync($"post:{id:N}");
            await cache.InvalidateAsync($"celeb:{post.AuthorId:N}");
            log.LogInformation("audit: post {PostId} deleted by {UserId}", id, me);
            return Results.NoContent();
        });

        api.MapGet("/users/{id:guid}/posts", async (Guid id, string? before, ClaimsPrincipal p, UserRepository users, GraphRepository graph, PostRepository posts, PostViewBuilder views) =>
        {
            var viewer = p.GetUserId();
            var author = await users.GetAsync(id);
            if (author is null || (id != viewer && await graph.IsBlockedEitherWayAsync(viewer, id))) return Results.NotFound();
            if (!await CanViewAsync(viewer, author, graph)) return Results.Problem("this account is private", statusCode: 403);
            Guid? cursor = Guid.TryParse(before, out var b) ? b : null;
            var ids = await posts.GetByAuthorAsync(id, cursor, 24);
            var loaded = await posts.GetManyAsync(ids.Select(x => x.PostId));
            var visible = ids.Select(x => loaded.GetValueOrDefault(x.PostId)).Where(x => x is { Status: PostStatus.Published }).Select(x => x!).ToList();
            return Results.Ok(new { items = await views.BuildAsync(visible, viewer), nextCursor = ids.Count == 24 ? ids[^1].PostId.ToString() : null });
        });

        // ---------------------------------------------------------------- engagement
        api.MapPost("/posts/{id:guid}/likes", async (Guid id, ClaimsPrincipal p, PostRepository posts, UserRepository users, GraphRepository graph, EngagementRepository engagement, TieredCache cache) =>
        {
            var me = p.GetUserId();
            var post = await VisiblePostAsync(id, me, posts, users, graph);
            if (post is null) return Results.NotFound();
            var changed = await engagement.LikeAsync(id, post.AuthorId, me);
            if (changed) await cache.InvalidateAsync(PostViewBuilder.CounterKey(id));
            return Results.Ok(new { liked = true, changed });
        });

        api.MapDelete("/posts/{id:guid}/likes", async (Guid id, ClaimsPrincipal p, PostRepository posts, EngagementRepository engagement, TieredCache cache) =>
        {
            var post = await posts.GetAsync(id);
            if (post is null) return Results.NotFound();
            var changed = await engagement.UnlikeAsync(id, post.AuthorId, p.GetUserId());
            if (changed) await cache.InvalidateAsync(PostViewBuilder.CounterKey(id));
            return Results.Ok(new { liked = false, changed });
        });

        api.MapGet("/posts/{id:guid}/comments", async (Guid id, string? before, ClaimsPrincipal p, PostRepository posts, UserRepository users, GraphRepository graph, EngagementRepository engagement) =>
        {
            var post = await VisiblePostAsync(id, p.GetUserId(), posts, users, graph);
            if (post is null) return Results.NotFound();
            Guid? cursor = Guid.TryParse(before, out var b) ? b : null;
            var items = await engagement.ListCommentsAsync(id, cursor, 30);
            return Results.Ok(new { items, nextCursor = items.Count == 30 ? items[^1].CommentId.ToString() : null });
        });

        api.MapPost("/posts/{id:guid}/comments", async (Guid id, CommentRequest req, HttpRequest http, ClaimsPrincipal p, PostRepository posts, UserRepository users,
            GraphRepository graph, EngagementRepository engagement, IdempotencyRepository idem, TieredCache cache) =>
        {
            var me = p.GetUserId();
            if (string.IsNullOrWhiteSpace(req.Body) || req.Body.Length > 1000) return Results.BadRequest(new { error = "comment 1-1000 chars" });
            var post = await VisiblePostAsync(id, me, posts, users, graph);
            if (post is null) return Results.NotFound();
            var commentId = Buckets.NewTimeUuid();
            if (http.Headers["Idempotency-Key"].FirstOrDefault() is { Length: > 0 and <= 128 } key)
            {
                var (claimed, existing) = await idem.ClaimAsync($"comment:{me:N}", key, commentId);
                if (!claimed) return Results.Ok(new { commentId = existing, replayed = true });
            }
            var comment = await engagement.AddCommentAsync(id, post.AuthorId, me, p.GetUsername(), req.Body.Trim(), commentId);
            await cache.InvalidateAsync(PostViewBuilder.CounterKey(id));
            return Results.Created($"/api/posts/{id}/comments/{comment.CommentId}", comment);
        });

        // ---------------------------------------------------------------- media status
        api.MapGet("/media/{id:guid}", async (Guid id, ClaimsPrincipal p, MediaRepository media, MediaUrlBuilder urls) =>
        {
            var m = await media.GetAsync(id);
            if (m is null || (m.OwnerId != p.GetUserId() && !p.IsInRole("admin"))) return Results.NotFound();
            return Results.Ok(new
            {
                m.MediaId, m.Status, m.Progress, kind = m.Kind.ToString(), m.Width, m.Height, m.DurationMs, m.ModerationState, m.FailureReason, m.Attempts,
                urls = m.Status == MediaStatus.Ready ? urls.Build(MediaUrlBuilder.FromRecord(m), privateMedia: false).Urls : null
            });
        });

        // ---------------------------------------------------------------- stories (extension)
        api.MapPost("/stories", async (StoryRequest req, ClaimsPrincipal p, MediaRepository media, StoryRepository stories, RedisCircuit redis, IEventPublisher bus) =>
        {
            var me = p.GetUserId();
            var m = await media.GetAsync(req.MediaId);
            if (m is null || m.OwnerId != me) return Results.NotFound();
            if (m.Status != MediaStatus.Ready || m.ModerationState is not ("Approved" or "NotReviewed")) return Results.Problem("media not ready", statusCode: 409);
            var story = new Story(Buckets.NewTimeUuid(), me, req.MediaId, [MediaUrlBuilder.FromRecord(m)], DateTimeOffset.UtcNow);
            await stories.AddAsync(story);
            var expires = story.CreatedAt.AddHours(24);
            // Index of authors with live stories: the tray only reads partitions of authors that have one.
            await redis.TryAsync(db => db.SortedSetAddAsync("stories:active", me.ToString("N"), expires.ToUnixTimeMilliseconds()));
            await bus.PublishAsync(new StoryPublished(story.StoryId, me, req.MediaId, expires));
            return Results.Created($"/api/users/{me}/stories", new { story.StoryId, expiresAt = expires });
        });

        api.MapGet("/stories/tray", async (ClaimsPrincipal p, GraphRepository graph, StoryRepository stories, UserRepository users, RedisCircuit redis, MediaUrlBuilder urls) =>
        {
            var me = p.GetUserId();
            var following = (await graph.GetFollowingAsync(me)).Append(me).ToList();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            List<Guid> active;
            var scores = await redis.TryAsync<double?[]>(db => db.SortedSetScoresAsync("stories:active", following.Select(f => (RedisValue)f.ToString("N")).ToArray()));
            active = scores is null
                ? following.Take(100).ToList() // Redis down: bounded direct reads
                : following.Where((_, i) => scores[i] is { } s && s > now).ToList();
            var results = new List<object>();
            foreach (var chunk in active.Chunk(32))
            {
                var lists = await Task.WhenAll(chunk.Select(a => stories.ListAsync(a, 10)));
                var profiles = await users.GetManyAsync(chunk);
                for (var i = 0; i < chunk.Length; i++)
                    if (lists[i].Count > 0 && profiles.TryGetValue(chunk[i], out var prof))
                        results.Add(new { authorId = chunk[i], prof.Username, stories = lists[i].Select(s => new { s.StoryId, s.CreatedAt, media = s.Media.Select(m => urls.Build(m, prof.IsPrivate)) }) });
            }
            return Results.Ok(results);
        });

        // ---------------------------------------------------------------- direct messages (extension)
        api.MapPost("/messages", async (MessageRequest req, ClaimsPrincipal p, UserRepository users, GraphRepository graph, MessageRepository messages) =>
        {
            var me = p.GetUserId();
            if (string.IsNullOrWhiteSpace(req.Body) || req.Body.Length > 1000) return Results.BadRequest(new { error = "message 1-1000 chars" });
            if (req.RecipientId == me || await users.GetAsync(req.RecipientId) is null || await graph.IsBlockedEitherWayAsync(me, req.RecipientId)) return Results.NotFound();
            var msg = await messages.SendAsync(me, req.RecipientId, req.Body.Trim());
            return Results.Created($"/api/conversations/{msg.ConversationId}/messages", msg);
        });

        api.MapGet("/conversations", async (ClaimsPrincipal p, MessageRepository messages, UserRepository users) =>
        {
            var convs = await messages.ListConversationsAsync(p.GetUserId());
            var profiles = await users.GetManyAsync(convs.Select(c => c.OtherUserId));
            return Results.Ok(convs.Select(c => new { c.ConversationId, c.OtherUserId, otherUsername = profiles.GetValueOrDefault(c.OtherUserId)?.Username, c.LastMessageAt, c.LastPreview }));
        });

        api.MapGet("/conversations/{id:guid}/messages", async (Guid id, string? before, ClaimsPrincipal p, MessageRepository messages) =>
        {
            if (!await messages.IsParticipantAsync(p.GetUserId(), id)) return Results.NotFound();
            Guid? cursor = Guid.TryParse(before, out var b) ? b : null;
            return Results.Ok(await messages.ListMessagesAsync(id, cursor));
        });

        // ---------------------------------------------------------------- moderation review (admin)
        var admin = app.MapGroup("/api/admin").RequireAuthorization("admin");
        admin.MapGet("/moderation", async (MediaRepository media) => Results.Ok(await media.ListModerationAsync()));
        admin.MapPost("/moderation/{mediaId:guid}/{decision}", async (Guid mediaId, string decision, MediaRepository media, IEventPublisher bus, PostRepository posts, ILogger<Program> log, ClaimsPrincipal p) =>
        {
            if (decision is not ("approve" or "reject")) return Results.BadRequest();
            var m = await media.GetAsync(mediaId);
            if (m is null) return Results.NotFound();
            await media.ResolveModerationAsync(mediaId, decision == "approve");
            log.LogInformation("audit: moderation {Decision} for media {MediaId} by {Admin}", decision, mediaId, p.GetUserId());
            if (decision == "approve")
                await bus.PublishAsync(new MediaProcessingCompleted(mediaId, m.OwnerId, m.Kind, m.Variants, m.Width, m.Height, m.DurationMs));
            else
                foreach (var postId in await posts.GetPendingForMediaAsync(mediaId)) await posts.SetStatusAsync(postId, PostStatus.Moderated);
            return Results.NoContent();
        });
    }

    private static async Task<ProfileDto?> ProfileAsync(Guid id, Guid viewer, UserRepository users, GraphRepository? graph)
    {
        var profile = await users.GetAsync(id);
        if (profile is null) return null;
        var counts = await users.GetCountsAsync(id);
        bool? follows = null, requested = null;
        if (graph is not null && id != viewer)
        {
            follows = await graph.IsFollowingAsync(viewer, id);
            requested = !follows.Value && profile.IsPrivate && await graph.HasRequestAsync(viewer, id);
        }
        return new ProfileDto(profile.UserId, profile.Username, profile.DisplayName, profile.Bio, profile.IsPrivate, profile.CelebrityState.ToString(),
            counts.Followers, counts.Following, counts.Posts, follows, requested);
    }

    /// <summary>Authoritative privacy check (Cassandra, LOCAL_QUORUM) - never served from cache.</summary>
    public static async Task<bool> CanViewAsync(Guid viewer, UserProfile author, GraphRepository graph) =>
        author.UserId == viewer || !author.IsPrivate || await graph.IsFollowingAsync(viewer, author.UserId);

    private static async Task<Post?> VisiblePostAsync(Guid id, Guid viewer, PostRepository posts, UserRepository users, GraphRepository graph)
    {
        var post = await posts.GetAsync(id);
        if (post is null || post.Status != PostStatus.Published) return null;
        if (post.AuthorId == viewer) return post;
        var author = await users.GetAsync(post.AuthorId);
        if (author is null || await graph.IsBlockedEitherWayAsync(viewer, post.AuthorId) || !await CanViewAsync(viewer, author, graph)) return null;
        return post;
    }
}

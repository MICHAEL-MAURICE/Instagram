using System.Text.Json;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Instagram.Social.Data;
using Microsoft.AspNetCore.SignalR;
using StackExchange.Redis;

namespace Instagram.Notifications.Api;

/// <summary>Persists and pushes user-facing notifications. Uses the durable Cassandra inbox (notifications are not idempotent).</summary>
public sealed class NotificationHandlers(NotificationRepository repo, UserRepository users, IHubContext<NotificationHub> hub) :
    IEventHandler<PostLiked>, IEventHandler<CommentCreated>, IEventHandler<UserFollowed>, IEventHandler<DirectMessageSent>,
    IEventHandler<MediaProcessingCompleted>, IEventHandler<MediaProcessingFailed>, IEventHandler<NotificationRequested>
{
    public async Task HandleAsync(PostLiked e, MessageContext c, CancellationToken ct)
    {
        if (e.UserId == e.PostAuthorId) return;
        await NotifyAsync(e.PostAuthorId, "like", e.UserId, e.PostId, $"{await Name(e.UserId)} liked your post", c);
    }

    public async Task HandleAsync(CommentCreated e, MessageContext c, CancellationToken ct)
    {
        if (e.AuthorId == e.PostAuthorId) return;
        await NotifyAsync(e.PostAuthorId, "comment", e.AuthorId, e.PostId, $"{await Name(e.AuthorId)} commented: {e.Preview}", c);
    }

    public async Task HandleAsync(UserFollowed e, MessageContext c, CancellationToken ct) =>
        await NotifyAsync(e.FolloweeId, "follow", e.FollowerId, e.FollowerId, $"{await Name(e.FollowerId)} started following you", c);

    public async Task HandleAsync(DirectMessageSent e, MessageContext c, CancellationToken ct)
    {
        await hub.Clients.Group(NotificationHub.Group(e.RecipientId)).SendAsync("message", new { e.ConversationId, e.MessageId, e.SenderId, e.Preview, e.At }, ct);
        await NotifyAsync(e.RecipientId, "dm", e.SenderId, e.ConversationId, $"{await Name(e.SenderId)}: {e.Preview}", c, persist: false);
    }

    public Task HandleAsync(MediaProcessingCompleted e, MessageContext c, CancellationToken ct) =>
        hub.Clients.Group(NotificationHub.Group(e.OwnerId)).SendAsync("media", new { e.MediaId, status = "Ready" }, ct);

    public Task HandleAsync(MediaProcessingFailed e, MessageContext c, CancellationToken ct) =>
        hub.Clients.Group(NotificationHub.Group(e.OwnerId)).SendAsync("media", new { e.MediaId, status = "Failed", e.Reason }, ct);

    public Task HandleAsync(NotificationRequested e, MessageContext c, CancellationToken ct) =>
        NotifyAsync(e.RecipientId, e.Kind, e.ActorId, e.SubjectId, e.Text, c);

    private async Task NotifyAsync(Guid recipient, string kind, Guid? actor, Guid? subject, string text, MessageContext ctx, bool persist = true)
    {
        var id = Buckets.NewTimeUuid(ctx.Envelope.OccurredAt); // inbox de-dup prevents repeats; time-ordered id for paging
        var n = new Notification(id, recipient, kind, actor, subject, text, ctx.Envelope.OccurredAt);
        if (persist) await repo.AddAsync(n);
        await hub.Clients.Group(NotificationHub.Group(recipient)).SendAsync("notification", new { n.NotificationId, n.Kind, n.ActorId, n.SubjectId, n.Body, n.CreatedAt });
    }

    private async Task<string> Name(Guid id) => (await users.GetAsync(id, Cassandra.ConsistencyLevel.LocalOne))?.Username ?? "someone";
}

/// <summary>
/// Subscribes to the fan-out workers' "feed:new" signal and pushes a tiny "new posts" event only
/// to followers connected to this instance (Redis pub/sub reaches every notification instance).
/// </summary>
public sealed class FeedSignalRelay(RedisCircuit redis, ConnectionTracker tracker, IHubContext<NotificationHub> hub, ILogger<FeedSignalRelay> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var channel = await redis.Multiplexer.GetSubscriber().SubscribeAsync(RedisChannel.Literal("feed:new"));
        channel.OnMessage(async msg =>
        {
            try
            {
                var signal = JsonSerializer.Deserialize<FeedSignal>(msg.Message.ToString(), EventSerializer.Options);
                if (signal is null) return;
                foreach (var viewer in signal.Viewers.Where(tracker.IsConnected))
                    await hub.Clients.Group(NotificationHub.Group(viewer)).SendAsync("feed", new { signal.PostId, signal.AuthorId }, stoppingToken);
            }
            catch (Exception ex) { logger.LogDebug(ex, "feed signal relay failed"); }
        });
        await Task.Delay(Timeout.Infinite, stoppingToken).ContinueWith(_ => { });
    }

    private sealed record FeedSignal(Guid PostId, Guid AuthorId, List<Guid> Viewers);
}

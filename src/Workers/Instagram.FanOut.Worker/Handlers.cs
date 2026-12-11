using System.Diagnostics;
using System.Text.Json;
using Cassandra;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Instagram.Feed.Core;
using Instagram.Social.Data;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Instagram.FanOut.Worker;

public sealed class PostPublishedHandler(FanOutCoordinator coordinator) : IEventHandler<PostPublished>
{
    public Task HandleAsync(PostPublished evt, MessageContext ctx, CancellationToken ct) => coordinator.HandlePublishedAsync(evt, ct);
}

/// <summary>
/// Writes one batch: Cassandra feed rows (bounded parallelism, idempotent upserts) then the warm
/// Redis feed caches, then a lightweight "new posts" signal for connected clients.
/// </summary>
public sealed class FanOutBatchHandler(FeedRepository feeds, FeedCache feedCache, RedisCircuit redis, FanOutTracker tracker,
    IOptions<FanOutOptions> options, ILogger<FanOutBatchHandler> logger) : IEventHandler<FanOutRequested>
{
    public async Task HandleAsync(FanOutRequested evt, MessageContext ctx, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref FanOutMetrics.LastBatchLagMs, (long)(DateTimeOffset.UtcNow - ctx.Envelope.OccurredAt).TotalMilliseconds);
        var cl = Enum.TryParse<ConsistencyLevel>(options.Value.FeedWriteConsistency, out var parsed) ? parsed : ConsistencyLevel.LocalOne;
        await Parallel.ForEachAsync(evt.FollowerIds, new ParallelOptions { MaxDegreeOfParallelism = options.Value.BatchWriteConcurrency, CancellationToken = ct },
            async (viewer, _) => await feeds.InsertAsync(viewer, evt.PostId, evt.AuthorId, cl));
        FanOutMetrics.FeedRowsWritten.Add(evt.FollowerIds.Count);

        // Cache update is an optimisation; if Redis is down the durable Cassandra rows are enough.
        await feedCache.AddToWarmFeedsAsync(evt.FollowerIds, evt.PostId, evt.AuthorId);
        await redis.TryAsync(async db => await redis.Multiplexer.GetSubscriber().PublishAsync(RedisChannel.Literal("feed:new"),
            JsonSerializer.Serialize(new { postId = evt.PostId, authorId = evt.AuthorId, viewers = evt.FollowerIds })));

        FanOutMetrics.BatchMs.Record(Telemetry.ElapsedMs(started));
        if (await tracker.BatchCompletedAsync(evt.PostId))
            FanOutMetrics.CompletionMs.Record((DateTimeOffset.UtcNow - evt.CreatedAt).TotalMilliseconds);
        logger.LogDebug("Batch {BatchKey}: {Count} feeds in {Ms:F1} ms", evt.BatchKey, evt.FollowerIds.Count, Telemetry.ElapsedMs(started));
    }
}

/// <summary>Graph changes: backfill on follow, cache invalidation on unfollow/block/delete, celebrity classification.</summary>
public sealed class GraphEventsHandler(
    PostRepository posts, FeedRepository feeds, FeedCache feedCache, UserRepository users, TieredCache cache,
    CelebrityClassifierService classifier, FanOutCoordinator coordinator, IOptions<FanOutOptions> options) :
    IEventHandler<UserFollowed>, IEventHandler<UserUnfollowed>, IEventHandler<UserBlocked>, IEventHandler<PostDeleted>, IEventHandler<CelebrityStatusChanged>
{
    public async Task HandleAsync(UserFollowed evt, MessageContext ctx, CancellationToken ct)
    {
        var followee = await users.GetAsync(evt.FolloweeId);
        if (followee is not null && followee.CelebrityState.FansOut())
        {
            // New follow: copy the followee's recent posts into the follower's feed so it is not empty.
            var recent = await posts.GetByAuthorAsync(evt.FolloweeId, null, options.Value.BackfillPosts, maxBuckets: 2);
            foreach (var (postId, status) in recent.Where(r => r.Status == PostStatus.Published))
                await feeds.InsertAsync(evt.FollowerId, postId, evt.FolloweeId, ConsistencyLevel.LocalOne);
        }
        await feedCache.InvalidateAsync(evt.FollowerId);
        await cache.InvalidateAsync($"following:{evt.FollowerId:N}");
        await classifier.EvaluateAsync(evt.FolloweeId, ct);
    }

    public async Task HandleAsync(UserUnfollowed evt, MessageContext ctx, CancellationToken ct)
    {
        // Pushed rows of the unfollowed author stay in Cassandra until TTL; the read path filters them by the follow set.
        await feedCache.InvalidateAsync(evt.FollowerId);
        await cache.InvalidateAsync($"following:{evt.FollowerId:N}");
        await classifier.EvaluateAsync(evt.FolloweeId, ct);
    }

    public async Task HandleAsync(UserBlocked evt, MessageContext ctx, CancellationToken ct)
    {
        await feedCache.InvalidateAsync(evt.BlockerId);
        await feedCache.InvalidateAsync(evt.BlockedId);
    }

    public async Task HandleAsync(PostDeleted evt, MessageContext ctx, CancellationToken ct)
    {
        await cache.InvalidateAsync($"post:{evt.PostId:N}");
        await cache.InvalidateAsync($"celeb:{evt.AuthorId:N}");
        await feedCache.InvalidateAsync(evt.AuthorId);
    }

    /// <summary>Demotion: followers did not receive pushed rows while the author was a celebrity - backfill recent posts.</summary>
    public async Task HandleAsync(CelebrityStatusChanged evt, MessageContext ctx, CancellationToken ct)
    {
        if (evt.To != CelebrityState.Demoting) return;
        var recent = await posts.GetByAuthorAsync(evt.UserId, null, 10, maxBuckets: 1);
        foreach (var (postId, status) in recent.Where(r => r.Status == PostStatus.Published))
            await coordinator.FanOutAsync(postId, evt.UserId, Instagram.BuildingBlocks.Cassandra.Buckets.TimeOf(postId), ct);
    }
}

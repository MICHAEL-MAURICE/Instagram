using System.Diagnostics;
using Cassandra;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Instagram.Feed.Core;
using Instagram.Social.Data;
using Microsoft.Extensions.Options;

namespace Instagram.FanOut.Worker;

/// <summary>
/// Regular-author publish path: enumerate followers bucket by bucket with paginated queries,
/// emit bounded FanOutRequested batches, checkpoint the paging state after each batch so a
/// crashed coordinator resumes instead of restarting. Celebrity path: no write fan-out at all
/// (the post is already in celebrity_recent_posts); only the shared celebrity cache is refreshed.
/// </summary>
public sealed class FanOutCoordinator(
    UserRepository users, GraphRepository graph, FeedRepository feeds, FeedCache feedCache, FeedRuntimeConfig runtime,
    IEventPublisher publisher, TieredCache cache, FanOutTracker tracker, IOptions<FanOutOptions> options, ILogger<FanOutCoordinator> logger)
{
    public async Task HandlePublishedAsync(PostPublished evt, CancellationToken ct)
    {
        var (strategy, _, _) = await runtime.GetAsync();
        // The author always sees their own post at the top of their feed.
        await feeds.InsertAsync(evt.AuthorId, evt.PostId, evt.AuthorId, ConsistencyLevel.LocalQuorum);
        await feedCache.AddToWarmFeedsAsync([evt.AuthorId], evt.PostId, evt.AuthorId);

        if (evt.AuthorState.IsPulled())
            await cache.InvalidateAsync($"celeb:{evt.AuthorId:N}"); // merge-on-read sees the new post immediately

        var fanOut = strategy switch
        {
            FeedStrategy.Push => true,
            FeedStrategy.Pull => false,
            _ => evt.AuthorState.FansOut()
        };
        if (!fanOut)
        {
            FanOutMetrics.PostsSkippedCelebrity.Add(1, new KeyValuePair<string, object?>("strategy", strategy.ToString()));
            logger.LogInformation("Post {PostId}: no write fan-out (strategy {Strategy}, author {State})", evt.PostId, strategy, evt.AuthorState);
            return;
        }
        await FanOutAsync(evt.PostId, evt.AuthorId, evt.CreatedAt, ct);
    }

    public async Task FanOutAsync(Guid postId, Guid authorId, DateTimeOffset createdAt, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var author = await users.GetAsync(authorId) ?? throw new PermanentFailureException("author missing");
        var pageSize = options.Value.FollowerPageSize;
        var totalBatches = 0;
        long followers = 0;

        await Parallel.ForEachAsync(Enumerable.Range(0, author.FollowerBuckets), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (bucket, token) =>
        {
            var progress = await feeds.GetProgressAsync(postId, bucket);
            if (progress is { Completed: true }) { Interlocked.Add(ref totalBatches, progress.Value.Pages); return; }
            var state = progress?.PagingState;
            var pages = progress?.Pages ?? 0;
            long enqueued = 0;
            while (!token.IsCancellationRequested)
            {
                var (page, next) = await graph.PageFollowersAsync(authorId, bucket, state, pageSize);
                if (page.Count > 0)
                {
                    // Deterministic batch key: a re-published batch after a crash is recognisable and harmless.
                    await publisher.PublishAsync(new FanOutRequested(postId, authorId, createdAt, $"{postId:N}:{bucket}:{pages}", page), token);
                    pages++;
                    enqueued += page.Count;
                    FanOutMetrics.BatchesPublished.Add(1);
                }
                state = next;
                await feeds.SaveProgressAsync(postId, bucket, state, pages, enqueued, completed: state is null);
                if (state is null) break;
            }
            Interlocked.Add(ref totalBatches, pages);
            Interlocked.Add(ref followers, enqueued);
        });

        FanOutMetrics.PostsFannedOut.Add(1);
        FanOutMetrics.CoordinatorMs.Record(Telemetry.ElapsedMs(started));
        if (await tracker.CoordinatorFinishedAsync(postId, totalBatches))
            FanOutMetrics.CompletionMs.Record((DateTimeOffset.UtcNow - createdAt).TotalMilliseconds);
        logger.LogInformation("Post {PostId}: fan-out enqueued {Followers} followers in {Batches} batches over {Buckets} buckets ({Ms:F0} ms)",
            postId, followers, totalBatches, author.FollowerBuckets, Telemetry.ElapsedMs(started));
    }
}

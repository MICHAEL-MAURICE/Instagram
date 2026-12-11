using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Storage;
using Instagram.Contracts;
using Instagram.Social.Data;
using Microsoft.Extensions.Options;

namespace Instagram.Maintenance.Worker;

public sealed class RewarmOptions
{
    /// <summary>Posts older than this are candidates for rewarming when they become popular again.</summary>
    public double MinAgeHours { get; set; } = 24;
    /// <summary>Likes within the 10-minute window that mark a post as "trending again".</summary>
    public int LikesPerWindow { get; set; } = 20;
    public string[] WarmVariants { get; set; } = ["w1080", "w720", "w480", "thumb", "poster", "480p"];
    public string CdnInternalUrl { get; set; } = "http://cdn";
}

/// <summary>
/// Engagement analytics stream consumer: per-minute counters + trending posts in Redis, and the
/// "old media becomes popular again" detector that triggers CDN rewarming (scenario 16).
/// At production scale this stream belongs on Kafka (replayable log, many independent consumers).
/// </summary>
public sealed class EngagementAnalytics(RedisCircuit redis, IEventPublisher publisher, PostRepository posts, IOptions<RewarmOptions> options)
    : IEventHandler<PostLiked>, IEventHandler<CommentCreated>
{
    public async Task HandleAsync(PostLiked e, MessageContext ctx, CancellationToken ct)
    {
        var minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        var window = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 600;
        long? velocity = await redis.TryAsync(async db =>
        {
            var b = db.CreateBatch();
            var t1 = b.StringIncrementAsync($"analytics:likes:{minute}");
            var t2 = b.KeyExpireAsync($"analytics:likes:{minute}", TimeSpan.FromHours(2));
            var t3 = b.SortedSetIncrementAsync("analytics:trending", e.PostId.ToString("N"), 1);
            var t4 = b.StringIncrementAsync($"velocity:{e.PostId:N}:{window}");
            var t5 = b.KeyExpireAsync($"velocity:{e.PostId:N}:{window}", TimeSpan.FromMinutes(20));
            b.Execute();
            await Task.WhenAll(t1, t2, t3, t4, t5);
            return (long?)await t4;
        });
        var o = options.Value;
        var age = DateTimeOffset.UtcNow - Buckets.TimeOf(e.PostId);
        if (velocity >= o.LikesPerWindow && age.TotalHours >= o.MinAgeHours)
        {
            // Once per post per day.
            var first = await redis.TryAsync(db => db.StringSetAsync($"rewarm:{e.PostId:N}", "1", TimeSpan.FromDays(1), StackExchange.Redis.When.NotExists));
            if (first)
            {
                var post = await posts.GetAsync(e.PostId, Cassandra.ConsistencyLevel.LocalOne);
                if (post is { Status: PostStatus.Published })
                    await publisher.PublishAsync(new MediaRewarmRequested(e.PostId, post.MediaIds, $"{velocity} likes/10min on a {age.TotalDays:F1}-day-old post"), ct);
            }
        }
    }

    public Task HandleAsync(CommentCreated e, MessageContext ctx, CancellationToken ct) =>
        redis.TryAsync(async db =>
        {
            var minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
            await db.StringIncrementAsync($"analytics:comments:{minute}");
            await db.KeyExpireAsync($"analytics:comments:{minute}", TimeSpan.FromHours(2));
            return true;
        });
}

/// <summary>
/// Rewarming: in production, objects that lifecycle moved to an archive tier would first be restored
/// (S3 RestoreObject / Glacier Instant Retrieval needs none); then the hot variants are requested through
/// the CDN so edge caches are populated before the traffic spike reaches the origin.
/// </summary>
public sealed class RewarmHandler(MediaRepository media, IHttpClientFactory http, IOptions<RewarmOptions> options, ILogger<RewarmHandler> logger) : IEventHandler<MediaRewarmRequested>
{
    public async Task HandleAsync(MediaRewarmRequested evt, MessageContext ctx, CancellationToken ct)
    {
        var client = http.CreateClient("cdn");
        var warmed = 0;
        foreach (var record in (await media.GetManyAsync(evt.MediaIds)).Values)
        foreach (var v in record.Variants.Where(v => options.Value.WarmVariants.Contains(v.Name)))
        {
            using var resp = await client.GetAsync($"{options.Value.CdnInternalUrl.TrimEnd('/')}/{v.Key}", HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.IsSuccessStatusCode) warmed++;
        }
        logger.LogInformation("Rewarmed {Count} variants for post {PostId}: {Reason}", warmed, evt.PostId, evt.Reason);
    }
}

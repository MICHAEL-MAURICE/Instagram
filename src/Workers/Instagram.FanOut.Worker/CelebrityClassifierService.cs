using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Instagram.Feed.Core;
using Instagram.Social.Data;
using Microsoft.Extensions.Options;

namespace Instagram.FanOut.Worker;

/// <summary>Applies <see cref="CelebrityClassifier"/> decisions and grows follower hash buckets.</summary>
public sealed class CelebrityClassifierService(
    UserRepository users, PostRepository posts, RedisCircuit redis, IEventPublisher publisher,
    IOptions<CelebrityPolicyOptions> policy, ILogger<CelebrityClassifierService> logger)
{
    private readonly CelebrityClassifier _classifier = new(policy.Value);

    public async Task EvaluateAsync(Guid userId, CancellationToken ct)
    {
        var profile = await users.GetAsync(userId);
        if (profile is null) return;
        var counts = await users.GetCountsAsync(userId);

        var buckets = CelebrityClassifier.FollowerBucketsFor(counts.Followers);
        if (buckets > profile.FollowerBuckets)
        {
            // Buckets only double: rows written under the old count are still enumerated (0..B-1).
            await users.SetFollowerBucketsAsync(userId, buckets);
            await redis.TryAsync(db => db.KeyDeleteAsync($"profile:{userId:N}"));
            logger.LogInformation("User {UserId}: follower buckets {Old} -> {New} ({Followers} followers)", userId, profile.FollowerBuckets, buckets, counts.Followers);
        }

        var recent = await posts.GetByAuthorAsync(userId, null, 100, maxBuckets: 1);
        var weekAgo = DateTimeOffset.UtcNow.AddDays(-7);
        var postsPerDay = recent.Count(r => Instagram.BuildingBlocks.Cassandra.Buckets.TimeOf(r.PostId) > weekAgo) / 7.0;
        var stats = new AuthorStats(counts.Followers, postsPerDay, ActiveFollowerRatio: 0.3, Interlocked.Read(ref FanOutMetrics.LastBatchLagMs));
        var decision = _classifier.Evaluate(profile.CelebrityState, stats, profile.CelebrityStateSince, DateTimeOffset.UtcNow);
        if (decision.Target == profile.CelebrityState) return;

        await users.SetCelebrityStateAsync(userId, decision.Target, DateTimeOffset.UtcNow);
        await redis.TryAsync(db => db.KeyDeleteAsync($"profile:{userId:N}"));
        await CelebrityDirectory.NotifyChangedAsync(redis, userId);
        await publisher.PublishAsync(new CelebrityStatusChanged(userId, profile.CelebrityState, decision.Target, counts.Followers, decision.Reason), ct);
        FanOutMetrics.ClassifierTransitions.Add(1, new KeyValuePair<string, object?>("to", decision.Target.ToString()));
        logger.LogInformation("User {UserId}: celebrity state {From} -> {To} ({Reason})", userId, profile.CelebrityState, decision.Target, decision.Reason);
    }
}

/// <summary>Advances accounts through the Promoting/Demoting grace windows.</summary>
public sealed class CelebrityTransitionSweeper(IServiceScopeFactory scopes, ILogger<CelebrityTransitionSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var users = scope.ServiceProvider.GetRequiredService<UserRepository>();
                var classifier = scope.ServiceProvider.GetRequiredService<CelebrityClassifierService>();
                foreach (var (id, state, _) in await users.GetCelebritiesAsync())
                    if (state is CelebrityState.Promoting or CelebrityState.Demoting or CelebrityState.Celebrity)
                        await classifier.EvaluateAsync(id, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(ex, "Celebrity sweep failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}

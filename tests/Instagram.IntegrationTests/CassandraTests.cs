using Cassandra;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.Contracts;
using Instagram.Feed.Core;
using Instagram.Social.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Instagram.IntegrationTests;

[Collection("infra")]
public class SocialGraphTests(Infrastructure infra)
{
    private T S<T>() where T : notnull => infra.Services.GetRequiredService<T>();

    private async Task<Guid> NewUser(string prefix = "u")
    {
        var id = Guid.NewGuid();
        Assert.True(await S<UserRepository>().CreateAsync(id, $"{prefix}{id:N}"[..20], "Test", DateTimeOffset.UtcNow));
        return id;
    }

    [Fact]
    public async Task UserProjectionIsIdempotentUnderConcurrentRedelivery()
    {
        // Username uniqueness is enforced by Identity (PostgreSQL unique index); the Cassandra profile is a
        // projection of UserRegistered. Redelivered events (same user id) must apply exactly once.
        var id = Guid.NewGuid();
        var name = "dup" + id.ToString("N")[..10];
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => S<UserRepository>().CreateAsync(id, name, "x", DateTimeOffset.UtcNow)));
        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(id, await S<UserRepository>().GetIdByUsernameAsync(name));
    }

    [Fact]
    public async Task FollowWritesBothDirectionsAndOutboxEventAtomically()
    {
        var a = await NewUser(); var b = await NewUser();
        Assert.True(await S<GraphRepository>().FollowAsync(a, b, 1));
        Assert.False(await S<GraphRepository>().FollowAsync(a, b, 1)); // idempotent
        Assert.True(await S<GraphRepository>().IsFollowingAsync(a, b));
        Assert.Contains(b, await S<GraphRepository>().GetFollowingAsync(a));
        var (followers, _) = await S<GraphRepository>().PageFollowersAsync(b, 0, null, 100);
        Assert.Contains(a, followers);

        // The UserFollowed event was written in the same logged batch.
        var db = S<CassandraSessionProvider>();
        var found = false;
        var minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        for (var shard = 0; shard < CassandraOutbox.Shards && !found; shard++)
            foreach (var bucket in new[] { minute - 1, minute })
                foreach (var row in await db.ExecuteAsync("t.outbox", "SELECT envelope FROM outbox_events WHERE shard=? AND bucket=?", ConsistencyLevel.One, true, shard, bucket))
                    if (row.GetValue<string>("envelope").Contains(a.ToString()) && row.GetValue<string>("envelope").Contains("graph.user-followed")) found = true;
        Assert.True(found, "UserFollowed outbox row missing");

        Assert.True(await S<GraphRepository>().UnfollowAsync(a, b));
        Assert.False(await S<GraphRepository>().IsFollowingAsync(a, b));
    }

    [Fact]
    public async Task FollowerPagingAcrossBucketsReturnsEveryFollowerExactlyOnce()
    {
        var celeb = await NewUser("c");
        const int followers = 1_500, buckets = 4;
        await S<UserRepository>().SetFollowerBucketsAsync(celeb, buckets);
        var ids = Enumerable.Range(0, followers).Select(_ => Guid.NewGuid()).ToList();
        foreach (var chunk in ids.Chunk(100))
            await Task.WhenAll(chunk.Select(f => S<GraphRepository>().SeedFollowAsync(f, celeb, buckets, DateTimeOffset.UtcNow)));

        var seen = new List<Guid>();
        for (var b = 0; b < buckets; b++)
        {
            byte[]? state = null;
            do
            {
                var (page, next) = await S<GraphRepository>().PageFollowersAsync(celeb, b, state, 200);
                seen.AddRange(page);
                state = next;
            } while (state is not null);
        }
        Assert.Equal(followers, seen.Count);
        Assert.Equal(followers, seen.Distinct().Count());
        Assert.Equal(ids.OrderBy(x => x), seen.OrderBy(x => x));
        Assert.Equal(followers, await S<GraphRepository>().CountFollowersAsync(celeb, buckets));
    }

    [Fact]
    public async Task BlocksAreVisibleFromBothSides()
    {
        var a = await NewUser(); var b = await NewUser();
        await S<GraphRepository>().FollowAsync(a, b, 1);
        await S<GraphRepository>().BlockAsync(b, a);
        Assert.True(await S<GraphRepository>().IsBlockedEitherWayAsync(a, b));
        Assert.True(await S<GraphRepository>().IsBlockedEitherWayAsync(b, a));
        Assert.False(await S<GraphRepository>().IsFollowingAsync(a, b)); // block removes the follow edge
    }
}

[Collection("infra")]
public class EngagementTests(Infrastructure infra)
{
    private T S<T>() where T : notnull => infra.Services.GetRequiredService<T>();

    [Fact]
    public async Task SameUserLikingConcurrentlyCountsOnce()
    {
        var post = Buckets.NewTimeUuid(); var author = Guid.NewGuid(); var user = Guid.NewGuid();
        var results = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => S<EngagementRepository>().LikeAsync(post, author, user)));
        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, (await S<EngagementRepository>().GetCountsAsync([post]))[post].Likes);
        Assert.Equal(1, await S<EngagementRepository>().CountLikesAsync(post));
    }

    [Fact]
    public async Task ManyUsersLikingConcurrentlyAreAllCounted()
    {
        var post = Buckets.NewTimeUuid(); var author = Guid.NewGuid();
        var users = Enumerable.Range(0, 200).Select(_ => Guid.NewGuid()).ToList();
        await Task.WhenAll(users.Select(u => S<EngagementRepository>().LikeAsync(post, author, u)));
        Assert.Equal(200, (await S<EngagementRepository>().GetCountsAsync([post]))[post].Likes);
        Assert.Equal(200, await S<EngagementRepository>().CountLikesAsync(post)); // spread over 16 like buckets
        Assert.Contains(post, await S<EngagementRepository>().LikedByAsync(users[0], [post]));
    }

    [Fact]
    public async Task UnlikeIsIdempotent()
    {
        var post = Buckets.NewTimeUuid(); var author = Guid.NewGuid(); var user = Guid.NewGuid();
        await S<EngagementRepository>().LikeAsync(post, author, user);
        Assert.True(await S<EngagementRepository>().UnlikeAsync(post, author, user));
        Assert.False(await S<EngagementRepository>().UnlikeAsync(post, author, user));
        Assert.Equal(0, (await S<EngagementRepository>().GetCountsAsync([post]))[post].Likes);
    }
}

[Collection("infra")]
public class FeedStorageTests(Infrastructure infra)
{
    [Fact]
    public async Task FeedRowsPageNewestFirstAcrossTimeBucketsWithStableCursor()
    {
        var repo = infra.Services.GetRequiredService<FeedRepository>();
        var viewer = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        // 30 posts spread over ~20 days => several 7-day partitions.
        var posts = Enumerable.Range(0, 30).Select(i => Buckets.NewTimeUuid(now.AddHours(-i * 16))).ToList();
        foreach (var p in posts) await repo.InsertAsync(viewer, p, Guid.NewGuid(), ConsistencyLevel.LocalQuorum);

        var collected = new List<Guid>();
        Guid? before = null;
        while (true)
        {
            var page = await repo.ReadAsync(viewer, before, 7, maxBuckets: 5);
            if (page.Count == 0) break;
            collected.AddRange(page.Select(e => e.PostId));
            before = page[^1].PostId;
        }
        Assert.Equal(posts, collected); // inserted newest-first
    }

    [Fact]
    public async Task DeletedFeedRowDisappears()
    {
        var repo = infra.Services.GetRequiredService<FeedRepository>();
        var viewer = Guid.NewGuid(); var post = Buckets.NewTimeUuid();
        await repo.InsertAsync(viewer, post, Guid.NewGuid(), ConsistencyLevel.LocalQuorum);
        await repo.DeleteAsync(viewer, post);
        Assert.Empty(await repo.ReadAsync(viewer, null, 10, 2, ConsistencyLevel.LocalQuorum));
    }
}

[Collection("infra")]
public class CelebrityClassifierStorageTests(Infrastructure infra)
{
    [Fact]
    public async Task CelebrityStateTransitionsAreListedForTheFeedDirectory()
    {
        var users = infra.Services.GetRequiredService<UserRepository>();
        var id = Guid.NewGuid();
        await users.CreateAsync(id, "celeb" + id.ToString("N")[..12], "Celeb", DateTimeOffset.UtcNow);
        await users.SetCelebrityStateAsync(id, CelebrityState.Promoting, DateTimeOffset.UtcNow);
        Assert.Contains(await users.GetCelebritiesAsync(), c => c.UserId == id && c.State == CelebrityState.Promoting);
        await users.SetCelebrityStateAsync(id, CelebrityState.Regular, DateTimeOffset.UtcNow);
        Assert.DoesNotContain(await users.GetCelebritiesAsync(), c => c.UserId == id);
        Assert.Equal(CelebrityState.Regular, (await users.GetAsync(id))!.CelebrityState);
    }
}

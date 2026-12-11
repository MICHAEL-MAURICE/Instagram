using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Instagram.Social.Data;

namespace Instagram.Ranking.Grpc;

/// <summary>
/// Updates viewer->author affinity and content-type preference from engagement events.
/// Values are bounded (affinity scaled into [0,1] at read time) and keys expire after 30 days idle.
/// </summary>
public sealed class FeatureUpdater(RedisCircuit redis, PostRepository posts) : IEventHandler<PostLiked>, IEventHandler<CommentCreated>
{
    public Task HandleAsync(PostLiked evt, MessageContext ctx, CancellationToken ct) => BumpAsync(evt.UserId, evt.PostAuthorId, evt.PostId, 0.1);
    public Task HandleAsync(CommentCreated evt, MessageContext ctx, CancellationToken ct) => BumpAsync(evt.AuthorId, evt.PostAuthorId, evt.PostId, 0.3);

    private async Task BumpAsync(Guid viewer, Guid author, Guid postId, double amount)
    {
        if (viewer == author) return;
        var post = await posts.GetAsync(postId, Cassandra.ConsistencyLevel.LocalOne);
        var kind = post?.Media.FirstOrDefault()?.Kind.ToString() ?? "Image";
        await redis.TryAsync(async db =>
        {
            var b = db.CreateBatch();
            var t1 = b.HashIncrementAsync($"affinity:{viewer:N}", author.ToString(), amount);
            var t2 = b.HashIncrementAsync($"kindpref:{viewer:N}", kind, 1);
            var t3 = b.KeyExpireAsync($"affinity:{viewer:N}", TimeSpan.FromDays(30));
            var t4 = b.KeyExpireAsync($"kindpref:{viewer:N}", TimeSpan.FromDays(30));
            b.Execute();
            await Task.WhenAll(t1, t2, t3, t4);
            return true;
        });
    }
}

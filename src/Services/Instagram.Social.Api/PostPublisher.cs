using Instagram.BuildingBlocks.Caching;
using Instagram.Contracts;
using Instagram.Social.Data;

namespace Instagram.Social.Api;

/// <summary>
/// Publishes a pending post once ALL of its media are Ready and approved. Called from the create
/// endpoint (media already processed) and from the MediaProcessingCompleted consumer (media
/// finished later). Both paths may race; publishing is idempotent at the data level.
/// </summary>
public sealed class PostPublisher(PostRepository posts, MediaRepository media, UserRepository users, TieredCache cache, ILogger<PostPublisher> logger)
{
    public async Task<string> TryPublishAsync(Guid postId)
    {
        var post = await posts.GetAsync(postId);
        if (post is null) return "missing";
        if (post.Status != PostStatus.PendingMedia) return post.Status;
        var records = await media.GetManyAsync(post.MediaIds);
        if (records.Count != post.MediaIds.Count) return PostStatus.PendingMedia;
        if (records.Values.Any(m => m.OwnerId != post.AuthorId))
        {
            logger.LogWarning("audit: post {PostId} references media not owned by author; failing", postId);
            await posts.SetStatusAsync(postId, PostStatus.Failed);
            return PostStatus.Failed;
        }
        if (records.Values.Any(m => m.Status == MediaStatus.Failed || m.ModerationState == "Rejected"))
        {
            await posts.SetStatusAsync(postId, records.Values.Any(m => m.ModerationState == "Rejected") ? PostStatus.Moderated : PostStatus.Failed);
            return PostStatus.Failed;
        }
        if (records.Values.Any(m => m.Status != MediaStatus.Ready || m.ModerationState is not ("Approved" or "NotReviewed")))
            return PostStatus.PendingMedia;

        var author = await users.GetAsync(post.AuthorId) ?? throw new InvalidOperationException("author missing");
        var stored = post.MediaIds.Select(id => MediaUrlBuilder.FromRecord(records[id])).ToList();
        await posts.PublishAsync(post with { AuthorPrivate = author.IsPrivate }, stored, author.CelebrityState);
        await users.IncrementAsync(post.AuthorId, "posts", 1);
        await cache.InvalidateAsync($"post:{postId:N}");
        logger.LogInformation("Post {PostId} published by {Author} ({State})", postId, post.AuthorId, author.CelebrityState);
        return PostStatus.Published;
    }
}

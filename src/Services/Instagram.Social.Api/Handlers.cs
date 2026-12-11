using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Instagram.Social.Data;

namespace Instagram.Social.Api;

public sealed class UserRegisteredHandler(UserRepository users, ILogger<UserRegisteredHandler> logger) : IEventHandler<UserRegistered>
{
    public async Task HandleAsync(UserRegistered evt, MessageContext ctx, CancellationToken ct)
    {
        var created = await users.CreateAsync(evt.UserId, evt.Username, evt.DisplayName, evt.RegisteredAt);
        logger.LogInformation("Profile {UserId} {State}", evt.UserId, created ? "created" : "already existed");
    }
}

/// <summary>Registers the media row in Queued state as soon as the upload completes (before a worker picks it up).</summary>
public sealed class UploadCompletedHandler(MediaRepository media) : IEventHandler<UploadCompleted>
{
    public Task HandleAsync(UploadCompleted evt, MessageContext ctx, CancellationToken ct) =>
        media.CreateQueuedAsync(evt.MediaId, evt.OwnerId, evt.Kind, evt.ContentType, evt.SizeBytes, evt.Sha256);
}

public sealed class MediaCompletedHandler(PostRepository posts, PostPublisher publisher) : IEventHandler<MediaProcessingCompleted>
{
    public async Task HandleAsync(MediaProcessingCompleted evt, MessageContext ctx, CancellationToken ct)
    {
        foreach (var postId in await posts.GetPendingForMediaAsync(evt.MediaId))
            await publisher.TryPublishAsync(postId);
    }
}

public sealed class MediaFailedHandler(PostRepository posts) : IEventHandler<MediaProcessingFailed>
{
    public async Task HandleAsync(MediaProcessingFailed evt, MessageContext ctx, CancellationToken ct)
    {
        foreach (var postId in await posts.GetPendingForMediaAsync(evt.MediaId))
            await posts.SetStatusAsync(postId, PostStatus.Failed);
    }
}

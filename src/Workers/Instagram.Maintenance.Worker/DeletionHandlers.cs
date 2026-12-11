using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Storage;
using Instagram.Contracts;
using Instagram.Social.Data;
using Microsoft.Extensions.Options;

namespace Instagram.Maintenance.Worker;

/// <summary>
/// Distributed deletion workflow (saga-like, idempotent steps tracked in deletion_jobs):
///   PostDeleted -> MediaDeletionRequested per media item
///   MediaDeletionRequested -> mark media Deleted -> delete derivatives (primary + replica region)
///                          -> delete quarantine original -> purge CDN -> job Completed
/// The post itself is already invisible (status tombstone checked on every read) before any of this runs.
/// </summary>
public sealed class DeletionHandlers(
    IEventPublisher publisher, MediaRepository media, DeletionJobRepository jobs, IObjectStorage storage, ReplicaStorage replica,
    IOptions<StorageOptions> storageOptions, ICdnInvalidator cdn, ILogger<DeletionHandlers> logger) : IEventHandler<PostDeleted>, IEventHandler<MediaDeletionRequested>
{
    public async Task HandleAsync(PostDeleted evt, MessageContext ctx, CancellationToken ct)
    {
        foreach (var m in evt.MediaIds)
            await publisher.PublishAsync(new MediaDeletionRequested(m, evt.AuthorId, $"post {evt.PostId} deleted"), ct, causationId: ctx.Envelope.MessageId.ToString());
    }

    public async Task HandleAsync(MediaDeletionRequested evt, MessageContext ctx, CancellationToken ct)
    {
        var jobId = evt.MediaId; // one deletion job per media item: re-delivery resumes the same job
        await jobs.CreateAsync(jobId, "media", evt.MediaId, evt.OwnerId);
        var done = await jobs.GetStepsAsync(jobId);
        var s = storageOptions.Value;
        var prefix = MediaUrls.MediaPrefix(evt.MediaId);
        var record = await media.GetAsync(evt.MediaId);
        var keys = record?.Variants.Select(v => v.Key).ToList() ?? [];

        await StepAsync("mark-deleted", () => media.MarkDeletedAsync(evt.MediaId));
        await StepAsync("delete-primary", () => storage.DeletePrefixAsync(s.MediaBucket, prefix, ct));
        await StepAsync("delete-replica", async () => { if (replica.Enabled) await replica.Storage!.DeletePrefixAsync(s.MediaBucket, prefix, ct); });
        await StepAsync("delete-original", () => storage.DeleteAsync(s.QuarantineBucket, MediaUrls.QuarantineKey(evt.MediaId), ct));
        await StepAsync("purge-cdn", () => cdn.InvalidateAsync(keys.Count > 0 ? keys.Select(k => "/" + k).ToList() : ["/" + prefix + "*"], ct));
        await jobs.CompleteAsync(jobId);
        logger.LogInformation("Media {MediaId} deleted everywhere ({Reason})", evt.MediaId, evt.Reason);

        async Task StepAsync(string name, Func<Task> action)
        {
            if (done.Contains(name)) return;
            await action();
            await jobs.MarkStepAsync(jobId, name);
        }
    }
}

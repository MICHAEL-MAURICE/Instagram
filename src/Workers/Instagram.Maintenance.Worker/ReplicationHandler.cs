using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Storage;
using Instagram.Contracts;
using Instagram.Social.Data;
using Microsoft.Extensions.Options;

namespace Instagram.Maintenance.Worker;

/// <summary>Second "region" object store. Locally a second MinIO; in AWS, S3 Cross-Region Replication does this natively.</summary>
public sealed class ReplicaStorage(IOptions<StorageOptions> options, ILogger<S3ObjectStorage> logger)
{
    public IObjectStorage? Storage { get; } = string.IsNullOrWhiteSpace(options.Value.ReplicaServiceUrl)
        ? null
        : new S3ObjectStorage(options.Value.ReplicaServiceUrl!, options.Value.ReplicaAccessKey ?? "", options.Value.ReplicaSecretKey ?? "", options.Value, logger);
    public bool Enabled => Storage is not null;
    public string Region => "replica";
}

/// <summary>
/// Application-level replication of derivatives to the secondary region with per-object status
/// tracking (replication_status). Idempotent: copying the same immutable key twice is harmless.
/// </summary>
public sealed class ReplicationHandler(IObjectStorage primary, ReplicaStorage replica, MediaRepository media, IOptions<StorageOptions> options, ILogger<ReplicationHandler> logger)
    : IEventHandler<MediaProcessingCompleted>
{
    public async Task HandleAsync(MediaProcessingCompleted evt, MessageContext ctx, CancellationToken ct)
    {
        if (!replica.Enabled) return;
        var bucket = options.Value.MediaBucket;
        var copied = 0;
        await foreach (var obj in primary.ListAsync(bucket, MediaUrls.MediaPrefix(evt.MediaId), ct))
        {
            if (await replica.Storage!.HeadAsync(bucket, obj.Key, ct) is { } existing && existing.Size == obj.Size)
            {
                await media.SetReplicationAsync(evt.MediaId, obj.Key, replica.Region, "Replicated", ctx.Attempt);
                continue;
            }
            var head = await primary.HeadAsync(bucket, obj.Key, ct);
            await using var s = await primary.OpenReadAsync(bucket, obj.Key, ct);
            var contentType = obj.Key.EndsWith(".webp") ? "image/webp" : obj.Key.EndsWith(".jpg") ? "image/jpeg" : obj.Key.EndsWith(".mp4") ? "video/mp4"
                : obj.Key.EndsWith(".m3u8") ? "application/vnd.apple.mpegurl" : obj.Key.EndsWith(".ts") ? "video/mp2t" : "application/octet-stream";
            await replica.Storage!.PutAsync(bucket, obj.Key, s, contentType, obj.Size, head?.Metadata.ToDictionary(), "public, max-age=31536000, immutable", ct);
            await media.SetReplicationAsync(evt.MediaId, obj.Key, replica.Region, "Replicated", ctx.Attempt);
            copied++;
        }
        logger.LogInformation("Replicated {Count} objects of media {MediaId} to {Region}", copied, evt.MediaId, replica.Region);
    }
}

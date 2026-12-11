using System.Text.Json;
using Instagram.BuildingBlocks.Storage;
using Instagram.Social.Data;
using Microsoft.Extensions.Options;

namespace Instagram.Maintenance.Worker;

public sealed class ReconciliationOptions
{
    public int IntervalSeconds { get; set; } = 60;
    /// <summary>Objects younger than this are never treated as orphans (processing may be in flight).</summary>
    public int OrphanGraceHours { get; set; } = 24;
    public int MaxObjectsPerRun { get; set; } = 5000;
}

/// <summary>
/// Periodic repair jobs:
///  * counter repair: replays reconciliation_tasks recorded when a counter write failed after its source row was written;
///  * orphan sweep: derivative objects whose media row is missing or Deleted are removed (covers crashed deletions,
///    uploads abandoned between promotion and registration, and manual mistakes).
/// </summary>
public sealed class ReconciliationJobs(IServiceScopeFactory scopes, IOptions<ReconciliationOptions> options, ILogger<ReconciliationJobs> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken).ContinueWith(_ => { });
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RepairCountersAsync(stoppingToken);
                await SweepOrphansAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(ex, "Reconciliation run failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(options.Value.IntervalSeconds), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task<int> RepairCountersAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var tasks = scope.ServiceProvider.GetRequiredService<ReconciliationRepository>();
        var engagement = scope.ServiceProvider.GetRequiredService<EngagementRepository>();
        var repaired = 0;
        foreach (var (taskId, postId, payload, _) in await tasks.ListAsync("post-counter-recount"))
        {
            var counter = JsonDocument.Parse(payload).RootElement.GetProperty("counter").GetString();
            if (counter == "likes")
            {
                var actual = await engagement.CountLikesAsync(postId);
                var current = (await engagement.GetCountsAsync([postId]))[postId].Likes;
                if (actual != current) await engagement.SetCounterAsync(postId, "likes", actual - current);
            }
            await tasks.CompleteAsync("post-counter-recount", taskId);
            repaired++;
        }
        if (repaired > 0) logger.LogInformation("Repaired {Count} post counters", repaired);
        return repaired;
    }

    public async Task<(int Scanned, int Deleted)> SweepOrphansAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var media = scope.ServiceProvider.GetRequiredService<MediaRepository>();
        var s = scope.ServiceProvider.GetRequiredService<IOptions<StorageOptions>>().Value;
        var grace = DateTime.UtcNow.AddHours(-options.Value.OrphanGraceHours);
        var checkedMedia = new Dictionary<Guid, bool>();
        int scanned = 0, deleted = 0;
        await foreach (var obj in storage.ListAsync(s.MediaBucket, "m/", ct))
        {
            if (++scanned > options.Value.MaxObjectsPerRun) break;
            var parts = obj.Key.Split('/');
            if (parts.Length < 4 || !Guid.TryParseExact(parts[2], "N", out var mediaId)) continue;
            if (obj.LastModified is { } lm && lm > grace) continue;
            if (!checkedMedia.TryGetValue(mediaId, out var orphan))
            {
                var record = await media.GetAsync(mediaId);
                orphan = record is null || record.Status == MediaStatus.Deleted;
                checkedMedia[mediaId] = orphan;
            }
            if (!orphan) continue;
            await storage.DeleteAsync(s.MediaBucket, obj.Key, ct);
            deleted++;
        }
        if (deleted > 0) logger.LogWarning("Orphan sweep removed {Deleted} objects (scanned {Scanned})", deleted, scanned);
        return (scanned, deleted);
    }
}

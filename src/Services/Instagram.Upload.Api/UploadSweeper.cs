using Instagram.BuildingBlocks.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Instagram.Upload.Api;

/// <summary>
/// Expires abandoned sessions and deletes their temporary chunks. Rows are claimed with
/// FOR UPDATE SKIP LOCKED so several upload-service replicas can sweep concurrently.
/// Also releases Completing claims left behind by a crashed instance.
/// </summary>
public sealed class UploadSweeper(IServiceScopeFactory scopes, IOptions<StorageOptions> storageOptions, IOptions<UploadOptions> options, ILogger<UploadSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await SweepAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Upload sweep failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task<int> SweepAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<UploadDb>();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var now = DateTimeOffset.UtcNow;

        var stale = now.AddSeconds(-options.Value.CompletionStaleSeconds * 5);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE uploads.upload_sessions SET "Status" = 'Uploading' WHERE "Status" = 'Completing' AND "CompletionStartedAt" < {stale}
            """, ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var expired = await db.Sessions.FromSqlInterpolated($"""
            SELECT *, xmin FROM uploads.upload_sessions
            WHERE "Status" IN ('Initiated','Uploading','Cancelled','Failed') AND "ExpiresAt" < {now}
            LIMIT 100 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        foreach (var s in expired)
        {
            await storage.DeletePrefixAsync(storageOptions.Value.TempBucket, MediaUrls.TempPrefix(s.Id), ct);
            await db.Chunks.Where(c => c.SessionId == s.Id).ExecuteDeleteAsync(ct);
            if (s.Status is UploadStatus.Initiated or UploadStatus.Uploading) s.Status = UploadStatus.Expired;
            s.UpdatedAt = now;
            s.ExpiresAt = now.AddYears(10); // tombstone kept for audit; never swept again
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (expired.Count > 0) logger.LogInformation("Expired {Count} upload sessions", expired.Count);
        return expired.Count;
    }
}

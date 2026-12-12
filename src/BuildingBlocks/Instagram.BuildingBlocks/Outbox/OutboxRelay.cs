using System.Text.Json;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Instagram.BuildingBlocks.Outbox;

/// <summary>
/// Polls undispatched outbox rows using FOR UPDATE SKIP LOCKED so multiple service instances can
/// relay concurrently without double-claiming a batch. If RabbitMQ is down rows stay pending and
/// are retried with backoff; nothing is lost (scenario 13). Dispatched rows are purged after a
/// retention window.
/// </summary>
public sealed class OutboxRelay<TDb>(IServiceScopeFactory scopes, IEventPublisher publisher, ILogger<OutboxRelay<TDb>> logger)
    : BackgroundService where TDb : DbContext, IHasOutbox
{
    private const int BatchSize = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastPurge = DateTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            int dispatched;
            try
            {
                dispatched = await DispatchBatchAsync(stoppingToken);
                if (DateTime.UtcNow - lastPurge > TimeSpan.FromMinutes(10))
                {
                    await PurgeAsync(stoppingToken);
                    lastPurge = DateTime.UtcNow;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Outbox relay iteration failed");
                dispatched = 0;
            }
            if (dispatched < BatchSize)
                try { await Task.Delay(dispatched == 0 ? 500 : 50, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task<int> DispatchBatchAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        // Table name comes from the EF model (schema-qualified per service), never from input.
        var entity = db.Model.FindEntityType(typeof(OutboxMessage))!;
        var table = entity.GetSchema() is { } schema ? $"\"{schema}\".\"{entity.GetTableName()}\"" : $"\"{entity.GetTableName()}\"";
        // EF1002: only the model-derived table name is interpolated; values are passed as parameters {0} and {1}.
#pragma warning disable EF1002
        var rows = await db.OutboxMessages
            .FromSqlRaw($$"""
                SELECT * FROM {{table}}
                WHERE "DispatchedAt" IS NULL AND ("NextAttemptAt" IS NULL OR "NextAttemptAt" <= {0})
                ORDER BY "CreatedAt" LIMIT {1} FOR UPDATE SKIP LOCKED
                """, now, BatchSize)
            .ToListAsync(ct);
#pragma warning restore EF1002
        if (rows.Count == 0) return 0;

        var ok = 0;
        foreach (var row in rows)
        {
            try
            {
                var env = JsonSerializer.Deserialize<EventEnvelope>(row.Envelope, EventSerializer.Options)!;
                await publisher.PublishEnvelopeAsync(env, ct);
                row.DispatchedAt = DateTimeOffset.UtcNow;
                ok++;
                Telemetry.OutboxDispatched.Add(1);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                row.Attempts++;
                row.LastError = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
                row.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(60, Math.Pow(2, row.Attempts)));
                Telemetry.OutboxFailures.Add(1);
                logger.LogWarning("Outbox publish failed for {Id} ({Type}) attempt {Attempts}: {Error}", row.Id, row.Type, row.Attempts, ex.Message);
                break; // broker likely unavailable: stop this batch, keep ordering roughly intact
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ok;
    }

    private async Task PurgeAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-3);
        var n = await db.OutboxMessages.Where(m => m.DispatchedAt != null && m.DispatchedAt < cutoff).ExecuteDeleteAsync(ct);
        if (n > 0) logger.LogInformation("Purged {Count} dispatched outbox rows", n);
    }
}

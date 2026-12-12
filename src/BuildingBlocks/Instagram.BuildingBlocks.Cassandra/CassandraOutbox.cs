using System.Text.Json;
using Cassandra;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Instagram.BuildingBlocks.Cassandra;

/// <summary>
/// Cassandra has no multi-partition ACID transactions, but a LOGGED batch guarantees that either
/// all of its mutations are eventually applied or none are (batchlog replay on coordinator failure).
/// Writing the business rows and the outbox row in one logged batch gives the same guarantee as a
/// relational outbox: if the post exists, its PostPublished event will be published (at least once).
/// </summary>
public sealed class CassandraOutbox(CassandraSessionProvider db, IHostEnvironment env)
{
    public const int Shards = 16;
    private const string InsertCql = "INSERT INTO outbox_events (shard, bucket, event_id, event_type, envelope) VALUES (?,?,?,?,?)";

    public async Task<BoundStatement> CreateStatementAsync<T>(T evt, string? correlationId = null) where T : IIntegrationEvent
    {
        var env1 = EventSerializer.Wrap(evt, env.ApplicationName, correlationId, messageId: Buckets.NewTimeUuid());
        var ps = await db.PrepareAsync(InsertCql);
        var shard = Buckets.Hash(env1.MessageId, Shards);
        var bucket = env1.OccurredAt.ToUnixTimeSeconds() / 60;
        return ps.Bind(shard, bucket, env1.MessageId, env1.Type, JsonSerializer.Serialize(env1, EventSerializer.Options));
    }

    /// <summary>Execute business statements + outbox events atomically (logged batch).</summary>
    public async Task ExecuteAtomicAsync(string name, IEnumerable<Statement> statements, params IIntegrationEvent[] events)
    {
        var batch = new BatchStatement().SetBatchType(BatchType.Logged);
        foreach (var s in statements) batch.Add(s);
        foreach (var e in events)
        {
            var m = typeof(CassandraOutbox).GetMethod(nameof(CreateStatementAsync))!.MakeGenericMethod(e.GetType());
            var stmt = await (Task<BoundStatement>)m.Invoke(this, [e, null])!;
            batch.Add(stmt);
        }
        batch.SetConsistencyLevel(ConsistencyLevel.LocalQuorum);
        await db.ExecuteAsync(batch, name);
    }
}

/// <summary>
/// Relays outbox events to RabbitMQ. Each shard is owned by one relay instance via an LWT lease
/// (renewed with TTL); partitions are (shard, minute) and are read from a per-shard checkpoint,
/// so rows never need deleting (no tombstone build-up) and expire through TTL.
/// </summary>
public sealed class CassandraOutboxRelay(CassandraSessionProvider db, IEventPublisher publisher, IHostEnvironment env, ILogger<CassandraOutboxRelay> logger) : BackgroundService
{
    private const int LeaseSeconds = 15;
    private readonly string _relay = env.ApplicationName;
    private readonly string _owner = Truncate($"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}", 64);
    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
    private readonly Dictionary<int, (long Bucket, Guid? Last)> _checkpoints = new();
    private readonly HashSet<int> _owned = new();
    private readonly Dictionary<int, DateTimeOffset> _ownedSince = new();
    private DateTime _lastLeaseRenewal = DateTime.MinValue;
    private DateTime _lastSweep = DateTime.UtcNow;
    // Ids published recently, used by the late-arrival sweep (bounded by time).
    private readonly Dictionary<Guid, DateTime> _recent = new();
    /// <summary>Only events older than this are relayed by the main pump, so in-flight writes from slightly
    /// skewed clocks are not skipped by the checkpoint. The sweep catches anything later still.</summary>
    private static readonly TimeSpan SafetyLag = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            var published = 0;
            try
            {
                if (DateTime.UtcNow - _lastLeaseRenewal > TimeSpan.FromSeconds(LeaseSeconds / 3))
                {
                    await RenewLeasesAsync();
                    _lastLeaseRenewal = DateTime.UtcNow;
                }
                foreach (var shard in _owned.ToArray())
                    published += await PumpShardAsync(shard, stoppingToken);
                if (DateTime.UtcNow - _lastSweep > TimeSpan.FromSeconds(30))
                {
                    foreach (var shard in _owned.ToArray()) published += await SweepShardAsync(shard, stoppingToken);
                    _lastSweep = DateTime.UtcNow;
                    var cutoff = DateTime.UtcNow.AddMinutes(-15);
                    foreach (var id in _recent.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList()) _recent.Remove(id);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Cassandra outbox relay iteration failed"); }
            try { await Task.Delay(published > 0 ? 20 : 250, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task RenewLeasesAsync()
    {
        for (var shard = 0; shard < CassandraOutbox.Shards; shard++)
        {
            RowSet rs;
            if (_owned.Contains(shard))
                rs = await db.ExecuteAsync("outbox.lease.renew", $"UPDATE outbox_leases USING TTL {LeaseSeconds} SET owner=? WHERE relay=? AND shard=? IF owner=?", ConsistencyLevel.LocalQuorum, false, _owner, _relay, shard, _owner);
            else
                rs = await db.ExecuteAsync("outbox.lease.acquire", $"INSERT INTO outbox_leases (relay, shard, owner) VALUES (?,?,?) IF NOT EXISTS USING TTL {LeaseSeconds}", ConsistencyLevel.LocalQuorum, false, _relay, shard, _owner);
            var applied = rs.First().GetValue<bool>("[applied]");
            if (applied) { if (_owned.Add(shard)) _ownedSince[shard] = DateTimeOffset.UtcNow; }
            else
            {
                _owned.Remove(shard); _checkpoints.Remove(shard); _ownedSince.Remove(shard);
                foreach (var k in _highWater.Keys.Where(k => k.Shard == shard).ToList()) _highWater.Remove(k);
            }
        }
    }

    // Per (shard, bucket) high-water mark of event ids already relayed by this process.
    private readonly Dictionary<(int Shard, long Bucket), Guid> _highWater = new();

    /// <summary>
    /// Relays new events of one shard. The checkpoint is the oldest minute bucket that may still receive
    /// writes ("open"); every open bucket up to now is read from its in-memory high-water mark. A bucket is
    /// sealed (checkpoint advances past it) once it is more than 2 minutes old, which tolerates writer clock
    /// skew. Events committed late *below* a high-water mark are caught by the periodic sweep.
    /// After a restart, open buckets beyond the persisted point are re-read: duplicates are possible
    /// (at-least-once) and absorbed by idempotent consumers.
    /// </summary>
    private async Task<int> PumpShardAsync(int shard, CancellationToken ct)
    {
        var nowBucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        if (!_checkpoints.TryGetValue(shard, out var cp))
        {
            var rs = await db.ExecuteAsync("outbox.cp.get", "SELECT bucket, last_event_id FROM outbox_checkpoints WHERE relay=? AND shard=?", ConsistencyLevel.LocalQuorum, true, _relay, shard);
            var row = rs.FirstOrDefault();
            cp = row is null ? (nowBucket - 5, null) : (row.GetValue<long>("bucket"), row.IsNull("last_event_id") ? null : row.GetValue<Guid>("last_event_id"));
            if (cp.Last is { } persisted) _highWater[(shard, cp.Bucket)] = persisted;
        }

        var published = 0;
        var upper = Buckets.MaxTimeUuid(DateTimeOffset.UtcNow - SafetyLag);
        for (var b = cp.Bucket; b <= nowBucket && !ct.IsCancellationRequested; b++)
        {
            while (true)
            {
                var hw = _highWater.TryGetValue((shard, b), out var h) ? h : (Guid?)null;
                RowSet rows = hw is { } last
                    ? await db.ExecuteAsync("outbox.read", "SELECT event_id, envelope FROM outbox_events WHERE shard=? AND bucket=? AND event_id > ? AND event_id <= ? LIMIT 200", ConsistencyLevel.LocalQuorum, true, shard, b, last, upper)
                    : await db.ExecuteAsync("outbox.read", "SELECT event_id, envelope FROM outbox_events WHERE shard=? AND bucket=? AND event_id <= ? LIMIT 200", ConsistencyLevel.LocalQuorum, true, shard, b, upper);
                var list = rows.ToList();
                foreach (var r in list)
                {
                    var id = r.GetValue<Guid>("event_id");
                    if (!_recent.ContainsKey(id))
                    {
                        var env = JsonSerializer.Deserialize<EventEnvelope>(r.GetValue<string>("envelope"), EventSerializer.Options)!;
                        await publisher.PublishEnvelopeAsync(env, ct); // throws if broker unavailable -> high-water not advanced
                        _recent[id] = DateTime.UtcNow;
                        published++;
                        Telemetry.OutboxDispatched.Add(1);
                    }
                    _highWater[(shard, b)] = id;
                }
                if (list.Count < 200) break;
            }
        }
        // Seal buckets that can no longer receive writes.
        while (cp.Bucket < nowBucket - 2)
        {
            _highWater.Remove((shard, cp.Bucket));
            cp = (cp.Bucket + 1, null);
        }
        cp = (cp.Bucket, _highWater.TryGetValue((shard, cp.Bucket), out var keep) ? keep : null);
        _checkpoints[shard] = cp;
        if (published > 0 || DateTime.UtcNow.Second % 10 == 0)
            await db.ExecuteAsync("outbox.cp.put", "INSERT INTO outbox_checkpoints (relay, shard, bucket, last_event_id) VALUES (?,?,?,?)", ConsistencyLevel.LocalQuorum, true, _relay, shard, cp.Bucket, cp.Last);
        return published;
    }

    /// <summary>Re-reads the last few minute buckets and publishes events the pump never saw
    /// (late commits behind the checkpoint). Duplicates after a restart are absorbed by idempotent consumers.</summary>
    private async Task<int> SweepShardAsync(int shard, CancellationToken ct)
    {
        var published = 0;
        var nowBucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        if (!_checkpoints.TryGetValue(shard, out var cp) || !_ownedSince.TryGetValue(shard, out var since)) return 0;
        for (var b = Math.Max(nowBucket - 10, 0); b <= nowBucket; b++)
        {
            var rows = await db.ExecuteAsync("outbox.sweep", "SELECT event_id, envelope FROM outbox_events WHERE shard=? AND bucket=?", ConsistencyLevel.LocalQuorum, true, shard, b);
            foreach (var r in rows)
            {
                var id = r.GetValue<Guid>("event_id");
                if (_recent.ContainsKey(id)) continue;
                // Anything at or before the checkpoint that we did not publish in this process lifetime.
                if (!_highWater.TryGetValue((shard, b), out var hw) && b >= cp.Bucket) continue; // pump has not read this bucket yet
                if (b >= cp.Bucket && Buckets.CompareTimeUuid(id, hw) > 0) continue;              // above high-water: pump's job
                // Only events written while this instance owned the shard (earlier ones were the previous owner's).
                if (Buckets.TimeOf(id) < since - TimeSpan.FromSeconds(10)) { _recent[id] = DateTime.UtcNow; continue; }
                var env = JsonSerializer.Deserialize<EventEnvelope>(r.GetValue<string>("envelope"), EventSerializer.Options)!;
                await publisher.PublishEnvelopeAsync(env, ct);
                _recent[id] = DateTime.UtcNow;
                published++;
                logger.LogInformation("Outbox sweep published late event {EventId} ({Type})", id, env.Type);
            }
        }
        return published;
    }
}

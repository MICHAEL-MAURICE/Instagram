using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Cassandra;
using Instagram.BuildingBlocks.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using CassandraISession = Cassandra.ISession;

namespace Instagram.BuildingBlocks.Cassandra;

/// <summary>
/// Owns the cluster/session (one per process, as recommended by the driver) and a prepared
/// statement cache. Token-aware + DC-aware load balancing sends each request to a replica in the
/// local data center; LOCAL_QUORUM is the default consistency level.
/// </summary>
public sealed class CassandraSessionProvider(IOptions<CassandraOptions> options, ILogger<CassandraSessionProvider> logger) : IAsyncDisposable
{
    private static readonly Histogram<double> QueryMs = Telemetry.Meter.CreateHistogram<double>("ig_cassandra_query_ms", "ms");
    private static readonly Counter<long> QueryErrors = Telemetry.Meter.CreateCounter<long>("ig_cassandra_errors_total");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, Task<PreparedStatement>> _prepared = new();
    private ICluster? _cluster;
    private CassandraISession? _session;
    public CassandraOptions Options => options.Value;

    public async Task<CassandraISession> GetSessionAsync(CancellationToken ct = default)
    {
        if (_session is not null) return _session;
        await _gate.WaitAsync(ct);
        try
        {
            if (_session is not null) return _session;
            var o = options.Value;
            var builder = Cluster.Builder()
                .AddContactPoints(o.ContactPoints.Length > 0 ? o.ContactPoints : ["localhost"])
                .WithPort(o.Port)
                .WithLoadBalancingPolicy(new TokenAwarePolicy(new DCAwareRoundRobinPolicy(o.LocalDatacenter)))
                .WithQueryOptions(new QueryOptions().SetConsistencyLevel(ConsistencyLevel.LocalQuorum).SetDefaultIdempotence(false))
                .WithReconnectionPolicy(new ExponentialReconnectionPolicy(500, 30_000))
                .WithSocketOptions(new SocketOptions().SetReadTimeoutMillis(o.ReadTimeoutMs).SetConnectTimeoutMillis(5000))
                .WithRetryPolicy(new DefaultRetryPolicy());
            if (o.SpeculativeDelayMs > 0)
                builder = builder.WithSpeculativeExecutionPolicy(new ConstantSpeculativeExecutionPolicy(o.SpeculativeDelayMs, 1));
            if (!string.IsNullOrEmpty(o.Username))
                builder = builder.WithCredentials(o.Username, o.Password ?? "");
            _cluster = builder.Build();

            var deadline = DateTime.UtcNow.AddSeconds(o.ConnectRetrySeconds);
            while (true)
            {
                try
                {
                    var s = await _cluster.ConnectAsync();
                    if (o.ApplySchema) await SchemaMigrator.ApplyAsync(s, o, logger);
                    s.ChangeKeyspace(o.Keyspace);
                    _session = s;
                    logger.LogInformation("Connected to Cassandra {Hosts} dc={Dc} keyspace={Keyspace}", string.Join(',', o.ContactPoints), o.LocalDatacenter, o.Keyspace);
                    return s;
                }
                catch (Exception ex) when (DateTime.UtcNow < deadline && ex is NoHostAvailableException or OperationTimedOutException or ReadTimeoutException or WriteTimeoutException or InvalidOperationException)
                {
                    logger.LogWarning("Cassandra not reachable yet ({Message}); retrying", ex.Message);
                    await Task.Delay(3000, ct);
                }
            }
        }
        finally { _gate.Release(); }
    }

    public async Task<PreparedStatement> PrepareAsync(string cql)
    {
        var session = await GetSessionAsync();
        var task = _prepared.GetOrAdd(cql, c => session.PrepareAsync(c));
        try { return await task; }
        catch { _prepared.TryRemove(cql, out _); throw; }
    }

    /// <summary>Execute with timing metrics + a trace span. Statement name is a low-cardinality label.</summary>
    public async Task<RowSet> ExecuteAsync(IStatement statement, string name)
    {
        var session = await GetSessionAsync();
        using var activity = Telemetry.Source.StartActivity($"cassandra {name}", ActivityKind.Client);
        activity?.SetTag("db.system", "cassandra");
        var t = Stopwatch.GetTimestamp();
        try
        {
            var rs = await session.ExecuteAsync(statement);
            QueryMs.Record(Telemetry.ElapsedMs(t), new KeyValuePair<string, object?>("statement", name));
            return rs;
        }
        catch (Exception ex)
        {
            QueryErrors.Add(1, new KeyValuePair<string, object?>("statement", name), new KeyValuePair<string, object?>("error", ex.GetType().Name));
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    public async Task<RowSet> ExecuteAsync(string name, string cql, ConsistencyLevel? cl, bool idempotent, params object?[] values)
    {
        var ps = await PrepareAsync(cql);
        var bound = ps.Bind(values).SetIdempotence(idempotent);
        if (cl is not null) bound.SetConsistencyLevel(cl.Value);
        return await ExecuteAsync(bound, name);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cluster is not null) await _cluster.ShutdownAsync();
    }
}

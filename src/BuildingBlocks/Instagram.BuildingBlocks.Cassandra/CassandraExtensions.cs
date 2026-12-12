using Cassandra;
using Instagram.BuildingBlocks.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Instagram.BuildingBlocks.Cassandra;

public static class CassandraExtensions
{
    public static IServiceCollection AddCassandra(this IServiceCollection services, IConfiguration cfg)
    {
        services.Configure<CassandraOptions>(cfg.GetSection("Cassandra"));
        services.AddSingleton<CassandraSessionProvider>();
        services.AddHealthChecks().AddCheck<CassandraHealthCheck>("cassandra", tags: ["ready"]);
        return services;
    }

    /// <summary>Durable Cassandra-backed inbox instead of the Redis one (for non-idempotent handlers).</summary>
    public static IServiceCollection AddCassandraInbox(this IServiceCollection services)
    {
        services.AddSingleton<IInboxStore, CassandraInboxStore>();
        return services;
    }

    public static T? Get<T>(this Row row, string column) => row.IsNull(column) ? default : row.GetValue<T>(column);
}

public sealed class CassandraHealthCheck(CassandraSessionProvider provider) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            var rs = await provider.ExecuteAsync(new SimpleStatement("SELECT release_version FROM system.local").SetConsistencyLevel(ConsistencyLevel.One), "health");
            var session = await provider.GetSessionAsync(ct);
            var hosts = session.Cluster.AllHosts();
            var up = hosts.Count(h => h.IsUp);
            return up == hosts.Count
                ? HealthCheckResult.Healthy($"{up}/{hosts.Count} nodes up, v{rs.First().GetValue<string>("release_version")}")
                : HealthCheckResult.Degraded($"{up}/{hosts.Count} nodes up");
        }
        catch (Exception ex) { return HealthCheckResult.Unhealthy("Cassandra unavailable", ex); }
    }
}

public sealed class CassandraInboxStore(CassandraSessionProvider db) : IInboxStore
{
    public async Task<bool> HasProcessedAsync(string consumer, Guid messageId, CancellationToken ct)
    {
        var rs = await db.ExecuteAsync("inbox.get", "SELECT message_id FROM inbox WHERE consumer=? AND message_id=?", ConsistencyLevel.LocalQuorum, true, consumer, messageId);
        return rs.Any();
    }

    public Task MarkProcessedAsync(string consumer, Guid messageId, CancellationToken ct) =>
        db.ExecuteAsync("inbox.put", "INSERT INTO inbox (consumer, message_id, processed_at) VALUES (?,?,?)", ConsistencyLevel.LocalQuorum, true, consumer, messageId, DateTimeOffset.UtcNow);
}

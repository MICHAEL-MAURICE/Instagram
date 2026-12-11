using System.Reflection;
using System.Text;
using Cassandra;
using Microsoft.Extensions.Logging;
using CassandraISession = Cassandra.ISession;

namespace Instagram.BuildingBlocks.Cassandra;

/// <summary>Applies the embedded, idempotent (IF NOT EXISTS) schema. Safe to run from every instance.</summary>
public static class SchemaMigrator
{
    public static async Task ApplyAsync(CassandraISession session, CassandraOptions options, ILogger logger)
    {
        foreach (var statement in LoadStatements(options))
        {
            var stmt = new SimpleStatement(statement).SetConsistencyLevel(ConsistencyLevel.All);
            try { await session.ExecuteAsync(stmt); }
            catch (Exception ex) when (ex is not NoHostAvailableException)
            {
                // ConsistencyLevel.All may fail on a degraded multi-node cluster; DDL is retried at default CL.
                logger.LogDebug(ex, "Schema statement retry at default CL");
                await session.ExecuteAsync(new SimpleStatement(statement));
            }
        }
        logger.LogInformation("Cassandra schema applied to keyspace {Keyspace}", options.Keyspace);
    }

    public static IEnumerable<string> LoadStatements(CassandraOptions options)
    {
        using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("schema.cql")
                           ?? throw new InvalidOperationException("schema.cql resource missing");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd().Replace("{{REPLICATION}}", options.Replication).Replace("instagram.", options.Keyspace + ".")
            .Replace("KEYSPACE IF NOT EXISTS instagram", "KEYSPACE IF NOT EXISTS " + options.Keyspace);
        var sb = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            var l = line.TrimEnd();
            if (l.TrimStart().StartsWith("--")) continue;
            sb.AppendLine(l);
        }
        return sb.ToString().Split(';').Select(s => s.Trim()).Where(s => s.Length > 0);
    }
}

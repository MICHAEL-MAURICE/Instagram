namespace Instagram.BuildingBlocks.Cassandra;

public sealed class CassandraOptions
{
    /// <summary>Empty = localhost. (No array default: the configuration binder appends to non-empty defaults.)</summary>
    public string[] ContactPoints { get; set; } = [];
    public int Port { get; set; } = 9042;
    public string LocalDatacenter { get; set; } = "datacenter1";
    public string Keyspace { get; set; } = "instagram";
    /// <summary>Replication map literal for CREATE KEYSPACE (see schema.cql).</summary>
    public string Replication { get; set; } = "{'class':'NetworkTopologyStrategy','datacenter1':1}";
    public bool ApplySchema { get; set; } = true;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public int ReadTimeoutMs { get; set; } = 5000;
    /// <summary>Speculative execution delay for idempotent reads (tail-latency mitigation). 0 = off.</summary>
    public int SpeculativeDelayMs { get; set; } = 0;
    public int ConnectRetrySeconds { get; set; } = 180;
}

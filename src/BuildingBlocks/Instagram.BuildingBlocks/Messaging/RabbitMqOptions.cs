namespace Instagram.BuildingBlocks.Messaging;

public sealed class RabbitMqOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string Username { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";
    /// <summary>Number of pooled publisher channels (each with publisher confirms enabled).</summary>
    public int PublisherChannels { get; set; } = 8;
    public int PublishTimeoutMs { get; set; } = 5000;
    /// <summary>Retry delays (seconds) for consumers. Attempts beyond the list go to the DLQ.</summary>
    /// <summary>Retry tiers in seconds. Configure as "1,5,30,120" (a string, because the configuration binder
    /// appends to array defaults instead of replacing them).</summary>
    public string RetryDelays { get; set; } = "1,5,30,120";
    public int[] RetryDelaysSeconds => RetryDelays.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();
    /// <summary>Quorum queues replicate across RabbitMQ nodes (Raft); classic queues are used for retry tiers.</summary>
    public bool UseQuorumQueues { get; set; } = true;
}

public sealed class ConsumerOptions
{
    public required string Queue { get; init; }
    public required string[] RoutingKeys { get; init; }
    /// <summary>Max messages processed concurrently by one instance (bounded concurrency + prefetch = backpressure).</summary>
    public ushort Concurrency { get; init; } = 8;
    /// <summary>Unacked messages the broker may push to this consumer. Defaults to 2x concurrency.</summary>
    public ushort? Prefetch { get; init; }
    /// <summary>Durable consumer name used for the inbox (de-duplication) table.</summary>
    public string? ConsumerName { get; init; }
    public bool UseInbox { get; init; } = true;
}

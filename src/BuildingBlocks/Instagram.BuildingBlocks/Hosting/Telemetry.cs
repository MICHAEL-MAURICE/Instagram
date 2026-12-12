using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Instagram.BuildingBlocks.Hosting;

/// <summary>
/// Single ActivitySource/Meter for all custom instrumentation. Every service registers the same
/// names with OpenTelemetry so spans from HTTP, RabbitMQ consumers, Cassandra and caches join
/// one distributed trace (upload -> processing -> publish -> fan-out -> feed read).
/// </summary>
public static class Telemetry
{
    public const string SourceName = "Instagram";
    public static readonly ActivitySource Source = new(SourceName, "1.0.0");
    public static readonly Meter Meter = new(SourceName, "1.0.0");

    // Messaging
    public static readonly Counter<long> MessagesPublished = Meter.CreateCounter<long>("ig_messages_published_total");
    public static readonly Counter<long> MessagesConsumed = Meter.CreateCounter<long>("ig_messages_consumed_total");
    public static readonly Counter<long> MessagesRetried = Meter.CreateCounter<long>("ig_messages_retried_total");
    public static readonly Counter<long> MessagesDeadLettered = Meter.CreateCounter<long>("ig_messages_dead_lettered_total");
    public static readonly Counter<long> MessagesDuplicate = Meter.CreateCounter<long>("ig_messages_duplicate_total");
    public static readonly Histogram<double> MessageHandlingMs = Meter.CreateHistogram<double>("ig_message_handling_ms", "ms");
    public static readonly Histogram<double> MessageQueueLatencyMs = Meter.CreateHistogram<double>("ig_message_queue_latency_ms", "ms");

    // Cache
    public static readonly Counter<long> CacheHits = Meter.CreateCounter<long>("ig_cache_hits_total");
    public static readonly Counter<long> CacheMisses = Meter.CreateCounter<long>("ig_cache_misses_total");
    public static readonly Counter<long> CacheErrors = Meter.CreateCounter<long>("ig_cache_errors_total");
    public static readonly Counter<long> CacheCoalesced = Meter.CreateCounter<long>("ig_cache_coalesced_total");

    // Edge
    public static readonly Counter<long> RateLimited = Meter.CreateCounter<long>("ig_rate_limited_total");

    // Outbox
    public static readonly Counter<long> OutboxDispatched = Meter.CreateCounter<long>("ig_outbox_dispatched_total");
    public static readonly Counter<long> OutboxFailures = Meter.CreateCounter<long>("ig_outbox_failures_total");

    // Storage
    public static readonly Histogram<double> StorageOpMs = Meter.CreateHistogram<double>("ig_storage_op_ms", "ms");
    public static readonly Counter<long> StorageBytes = Meter.CreateCounter<long>("ig_storage_bytes_total", "By");

    public static double ElapsedMs(long startTimestamp) => Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
}

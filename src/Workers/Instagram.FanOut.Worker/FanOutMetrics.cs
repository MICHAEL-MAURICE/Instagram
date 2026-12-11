using System.Diagnostics.Metrics;
using Instagram.BuildingBlocks.Hosting;

namespace Instagram.FanOut.Worker;

public static class FanOutMetrics
{
    public static readonly Counter<long> FeedRowsWritten = Telemetry.Meter.CreateCounter<long>("ig_fanout_feed_rows_total");
    public static readonly Counter<long> BatchesPublished = Telemetry.Meter.CreateCounter<long>("ig_fanout_batches_published_total");
    public static readonly Counter<long> PostsSkippedCelebrity = Telemetry.Meter.CreateCounter<long>("ig_fanout_skipped_celebrity_total");
    public static readonly Counter<long> PostsFannedOut = Telemetry.Meter.CreateCounter<long>("ig_fanout_posts_total");
    public static readonly Histogram<double> BatchMs = Telemetry.Meter.CreateHistogram<double>("ig_fanout_batch_ms", "ms");
    public static readonly Histogram<double> CoordinatorMs = Telemetry.Meter.CreateHistogram<double>("ig_fanout_coordinator_ms", "ms");
    /// <summary>Post creation -> last follower batch written ("time until every follower can see it via push").</summary>
    public static readonly Histogram<double> CompletionMs = Telemetry.Meter.CreateHistogram<double>("ig_fanout_completion_ms", "ms");
    public static readonly Counter<long> ClassifierTransitions = Telemetry.Meter.CreateCounter<long>("ig_celebrity_transitions_total");
    public static long LastBatchLagMs;

    static FanOutMetrics()
    {
        Telemetry.Meter.CreateObservableGauge("ig_fanout_queue_lag_ms", () => Interlocked.Read(ref LastBatchLagMs));
    }
}

using System.Diagnostics.Metrics;
using Grpc.Core;
using Instagram.BuildingBlocks.Hosting;
using Instagram.Feed.Core;
using Instagram.Ranking.Protos;
using Microsoft.Extensions.Options;

namespace Instagram.Feed.Api;

/// <summary>
/// Calls the ranking service with a hard deadline and a circuit breaker. Any failure returns null
/// so the caller falls back to chronological order: the feed stays available when ranking is not.
/// </summary>
public sealed class RankingClient(Ranker.RankerClient client, IOptions<FeedOptions> options, ILogger<RankingClient> logger)
{
    private static readonly Counter<long> Fallbacks = Telemetry.Meter.CreateCounter<long>("ig_feed_ranking_fallback_total");
    private int _failures;
    private long _openUntil;

    public bool CircuitOpen => DateTime.UtcNow.Ticks < Interlocked.Read(ref _openUntil);

    public async Task<(IReadOnlyList<(Guid PostId, double Score)>? Ranked, string Reason)> RankAsync(Guid viewer, IReadOnlyList<RankingCandidate> candidates, CancellationToken ct)
    {
        if (CircuitOpen) { Fallbacks.Add(1, new KeyValuePair<string, object?>("reason", "circuit-open")); return (null, "circuit-open"); }
        var req = new RankRequest { ViewerId = viewer.ToString(), Algorithm = options.Value.RankingAlgorithm };
        req.Candidates.AddRange(candidates.Select(c => new RankCandidate
        {
            PostId = c.PostId.ToString(), AuthorId = c.AuthorId.ToString(), CreatedUnixMs = c.CreatedAt.ToUnixTimeMilliseconds(),
            Likes = c.Likes, Comments = c.Comments, MediaKind = c.MediaKind
        }));
        try
        {
            var resp = await client.RankAsync(req, deadline: DateTime.UtcNow.AddMilliseconds(options.Value.RankingTimeoutMs), cancellationToken: ct);
            Interlocked.Exchange(ref _failures, 0);
            return (resp.Results.Select(r => (Guid.Parse(r.PostId), r.Score)).ToList(), resp.Algorithm);
        }
        catch (RpcException ex) when (!ct.IsCancellationRequested)
        {
            var reason = ex.StatusCode == StatusCode.DeadlineExceeded ? "timeout" : "error:" + ex.StatusCode;
            Fallbacks.Add(1, new KeyValuePair<string, object?>("reason", reason));
            // Consecutive-failure breaker. The threshold is deliberately above the number of requests that can
            // time out together in one burst (observed: 9 concurrent cold-start timeouts tripped a threshold of 5
            // and forced 10 s of chronological feeds). Short open window = quick half-open probe.
            if (Interlocked.Increment(ref _failures) >= options.Value.RankingCircuitFailures)
            {
                Interlocked.Exchange(ref _failures, 0);
                Interlocked.Exchange(ref _openUntil, DateTime.UtcNow.AddSeconds(options.Value.RankingCircuitOpenSeconds).Ticks);
                logger.LogWarning("Ranking circuit opened for {Seconds}s after {Failures} consecutive failures ({Reason})",
                    options.Value.RankingCircuitOpenSeconds, options.Value.RankingCircuitFailures, reason);
            }
            return (null, reason);
        }
    }
}

/// <summary>Opens the HTTP/2 channel and JITs the ranking path at startup so the first user request
/// does not hit the 150 ms deadline on a cold connection (observed in the smoke test).</summary>
public sealed class RankingWarmup(Ranker.RankerClient client, ILogger<RankingWarmup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        for (var attempt = 1; attempt <= 30 && !stoppingToken.IsCancellationRequested; attempt++)
        {
            try
            {
                // Realistic-size, concurrent requests: JIT both sides of the call path and open several HTTP/2 streams.
                var req = new RankRequest { ViewerId = Guid.Empty.ToString(), Algorithm = "weighted" };
                for (var i = 0; i < 60; i++)
                    req.Candidates.Add(new RankCandidate { PostId = Guid.NewGuid().ToString(), AuthorId = Guid.NewGuid().ToString(), CreatedUnixMs = i, MediaKind = "Image" });
                for (var round = 0; round < 5; round++)
                    await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => client.RankAsync(req, deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: stoppingToken).ResponseAsync));
                logger.LogInformation("Ranking channel warmed up (attempt {Attempt})", attempt);
                return;
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }
}

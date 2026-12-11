using System.Diagnostics;
using System.Diagnostics.Metrics;
using Grpc.Core;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Hosting;
using Instagram.Feed.Core;
using Instagram.Ranking.Protos;
using Microsoft.Extensions.Options;

namespace Instagram.Ranking.Grpc;

public sealed class RankingServiceOptions
{
    /// <summary>Failure injection: add latency to every call (exercise the feed's ranking timeout).</summary>
    public int ArtificialDelayMs { get; set; }
    /// <summary>Failure injection: fraction of calls that fail with UNAVAILABLE.</summary>
    public double FailureRate { get; set; }
}

public sealed class RankerService(FeatureStore features, IOptions<WeightedRankingOptions> weights, IOptions<RankingServiceOptions> options) : Ranker.RankerBase
{
    private static readonly Histogram<double> RankMs = Telemetry.Meter.CreateHistogram<double>("ig_ranking_ms", "ms");
    private readonly WeightedRanking _weighted = new(weights.Value);
    private readonly ChronologicalRanking _chrono = new();

    public override async Task<RankResponse> Rank(RankRequest request, ServerCallContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var o = options.Value;
        if (o.ArtificialDelayMs > 0) await Task.Delay(o.ArtificialDelayMs, context.CancellationToken);
        if (o.FailureRate > 0 && Random.Shared.NextDouble() < o.FailureRate) throw new RpcException(new Status(StatusCode.Unavailable, "injected failure"));
        if (request.Candidates.Count > 500) throw new RpcException(new Status(StatusCode.InvalidArgument, "max 500 candidates"));

        var viewer = Guid.Parse(request.ViewerId);
        IRankingAlgorithm algo = request.Algorithm == "chronological" ? _chrono : _weighted;
        var (viewerFeatures, cached) = algo == _weighted ? await features.GetAsync(viewer, context.CancellationToken) : (ViewerFeatures.Empty, true);
        var candidates = request.Candidates.Select(c => new RankingCandidate(Guid.Parse(c.PostId), Guid.Parse(c.AuthorId),
            DateTimeOffset.FromUnixTimeMilliseconds(c.CreatedUnixMs), c.Likes, c.Comments, c.MediaKind)).ToList();
        var ranked = algo.Rank(candidates, viewerFeatures, DateTimeOffset.UtcNow);
        var response = new RankResponse { Algorithm = algo.Name, FeaturesCached = cached };
        response.Results.AddRange(ranked.Select(r => new ScoredPost { PostId = r.PostId.ToString(), Score = r.Score }));
        RankMs.Record(Telemetry.ElapsedMs(started), new KeyValuePair<string, object?>("algorithm", algo.Name));
        return response;
    }
}

/// <summary>
/// Ranking-feature cache. Viewer features (author affinity, content-type preference) are kept in
/// Redis hashes, updated asynchronously from engagement events, and cached in-process for 30s.
/// </summary>
public sealed class FeatureStore(TieredCache cache, RedisCircuit redis)
{
    private static readonly CachePolicy Policy = new() { L1Ttl = TimeSpan.FromSeconds(30), UseL2 = false };

    public async Task<(ViewerFeatures, bool Cached)> GetAsync(Guid viewer, CancellationToken ct)
    {
        var hit = true;
        var f = await cache.GetOrCreateAsync($"features:{viewer:N}", async token =>
        {
            hit = false;
            var affinity = await redis.TryAsync(db => db.HashGetAllAsync($"affinity:{viewer:N}"), []);
            var kinds = await redis.TryAsync(db => db.HashGetAllAsync($"kindpref:{viewer:N}"), []);
            var aff = (affinity ?? []).Where(e => Guid.TryParse(e.Name.ToString(), out _))
                .ToDictionary(e => Guid.Parse(e.Name.ToString()), e => (double)e.Value);
            var total = (kinds ?? []).Sum(e => (double)e.Value);
            var pref = (kinds ?? []).ToDictionary(e => e.Name.ToString(), e => total > 0 ? (double)e.Value / total : 0);
            return new FeatureBox(aff, pref);
        }, Policy, ct);
        return (new ViewerFeatures(f!.Affinity, f.KindPreference), hit);
    }

    public sealed record FeatureBox(Dictionary<Guid, double> Affinity, Dictionary<string, double> KindPreference);
}

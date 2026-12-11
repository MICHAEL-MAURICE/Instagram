using Instagram.BuildingBlocks.Caching;
using Instagram.Feed.Core;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Instagram.Social.Data;

/// <summary>
/// Feed strategy / visibility / ranking switches that can be flipped at runtime for experiments
/// (Redis hash "config:feed"), falling back to static configuration. Read through a 2s local cache.
/// </summary>
public sealed class FeedRuntimeConfig(RedisCircuit redis, IOptions<FeedOptions> options)
{
    private const string Key = "config:feed";
    private (DateTime At, FeedStrategy Strategy, VisibilityMode Visibility, bool Ranking) _cached;

    public async Task<(FeedStrategy Strategy, VisibilityMode Visibility, bool RankingEnabled)> GetAsync()
    {
        var c = _cached;
        if (DateTime.UtcNow - c.At < TimeSpan.FromSeconds(2)) return (c.Strategy, c.Visibility, c.Ranking);
        var o = options.Value;
        var values = await redis.TryAsync(db => db.HashGetAsync(Key, ["strategy", "visibility", "ranking"]), null);
        var strategy = values?[0] is { HasValue: true } s && Enum.TryParse<FeedStrategy>(s.ToString(), true, out var fs) ? fs : o.Strategy;
        var visibility = values?[1] is { HasValue: true } v && Enum.TryParse<VisibilityMode>(v.ToString(), true, out var vm) ? vm : o.Visibility;
        var ranking = values?[2] is { HasValue: true } r && bool.TryParse(r.ToString(), out var rb) ? rb : o.RankingEnabled;
        _cached = (DateTime.UtcNow, strategy, visibility, ranking);
        return (strategy, visibility, ranking);
    }

    public async Task<bool> SetAsync(FeedStrategy? strategy, VisibilityMode? visibility, bool? ranking)
    {
        var entries = new List<HashEntry>();
        if (strategy is { } s) entries.Add(new("strategy", s.ToString()));
        if (visibility is { } v) entries.Add(new("visibility", v.ToString()));
        if (ranking is { } r) entries.Add(new("ranking", r.ToString()));
        _cached = default;
        return await redis.TryAsync(async db => { await db.HashSetAsync(Key, entries.ToArray()); return true; });
    }
}

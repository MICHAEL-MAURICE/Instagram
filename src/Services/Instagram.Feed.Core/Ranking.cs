namespace Instagram.Feed.Core;

public sealed record RankingCandidate(Guid PostId, Guid AuthorId, DateTimeOffset CreatedAt, long Likes, long Comments, string MediaKind);

/// <summary>Features about the viewer, served from the ranking-feature cache.</summary>
public sealed record ViewerFeatures(IReadOnlyDictionary<Guid, double> AuthorAffinity, IReadOnlyDictionary<string, double> KindPreference)
{
    public static readonly ViewerFeatures Empty = new(new Dictionary<Guid, double>(), new Dictionary<string, double>());
}

public sealed class WeightedRankingOptions
{
    public double RecencyWeight { get; set; } = 1.0;
    /// <summary>Hours for the recency score to halve.</summary>
    public double RecencyHalfLifeHours { get; set; } = 12;
    public double AffinityWeight { get; set; } = 0.8;
    public double PopularityWeight { get; set; } = 0.3;
    public double KindPreferenceWeight { get; set; } = 0.2;
    public double CommentToLikeRatio { get; set; } = 3;
}

public interface IRankingAlgorithm
{
    string Name { get; }
    IReadOnlyList<(Guid PostId, double Score)> Rank(IReadOnlyList<RankingCandidate> candidates, ViewerFeatures features, DateTimeOffset now);
}

public sealed class ChronologicalRanking : IRankingAlgorithm
{
    public string Name => "chronological";
    public IReadOnlyList<(Guid PostId, double Score)> Rank(IReadOnlyList<RankingCandidate> candidates, ViewerFeatures features, DateTimeOffset now) =>
        candidates.OrderByDescending(c => c.CreatedAt).Select(c => (c.PostId, (double)c.CreatedAt.ToUnixTimeMilliseconds())).ToList();
}

/// <summary>
/// Transparent linear model: score = w_r * 2^(-age/halfLife) + w_a * affinity + w_p * log1p(engagement)/10 + w_k * kindPref.
/// Hand-tuned weights, not a trained model (see docs/architecture/ranking.md).
/// </summary>
public sealed class WeightedRanking(WeightedRankingOptions options) : IRankingAlgorithm
{
    public string Name => "weighted";

    public IReadOnlyList<(Guid PostId, double Score)> Rank(IReadOnlyList<RankingCandidate> candidates, ViewerFeatures features, DateTimeOffset now) =>
        candidates.Select(c => (c.PostId, Score(c, features, now)))
            .OrderByDescending(x => x.Item2)
            .ToList();

    public double Score(RankingCandidate c, ViewerFeatures f, DateTimeOffset now)
    {
        var ageHours = Math.Max(0, (now - c.CreatedAt).TotalHours);
        var recency = Math.Pow(2, -ageHours / options.RecencyHalfLifeHours);
        var affinity = f.AuthorAffinity.TryGetValue(c.AuthorId, out var a) ? Math.Min(1, a) : 0;
        var popularity = Math.Log(1 + c.Likes + options.CommentToLikeRatio * c.Comments) / 10.0;
        var kind = f.KindPreference.TryGetValue(c.MediaKind, out var k) ? Math.Min(1, k) : 0;
        return options.RecencyWeight * recency + options.AffinityWeight * affinity
             + options.PopularityWeight * Math.Min(1, popularity) + options.KindPreferenceWeight * kind;
    }
}

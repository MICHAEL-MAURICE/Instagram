using Instagram.Contracts;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.Feed.Core;

namespace Instagram.UnitTests;

public class FeedCursorTests
{
    [Fact]
    public void RoundTrips()
    {
        var id = Guid.NewGuid();
        Assert.True(FeedCursor.TryDecode(new FeedCursor(id).Encode(), out var c));
        Assert.Equal(id, c.BeforePostId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-base64!!")]
    [InlineData("AAAA")]
    [InlineData("AgAAAAAAAAAAAAAAAAAAAAAA")] // wrong version byte
    public void RejectsMalformedOrForeignCursors(string? value) => Assert.False(FeedCursor.TryDecode(value, out _));

    [Fact]
    public void RejectsOversizedInput() => Assert.False(FeedCursor.TryDecode(new string('A', 500), out _));
}

public class FeedMergerTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
    private static FeedCandidate C(int minutesAgo, CandidateSource s, Guid? author = null, DateTimeOffset? now = null)
    {
        var at = (now ?? new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)).AddMinutes(-minutesAgo);
        return new FeedCandidate(Buckets.NewTimeUuid(at), author ?? A, at, s);
    }

    [Fact]
    public void MergesNewestFirstAndCutsWindow()
    {
        var push = new[] { C(1, CandidateSource.Push), C(5, CandidateSource.Push), C(9, CandidateSource.Push) };
        var celeb = new[] { C(2, CandidateSource.Celebrity, B), C(7, CandidateSource.Celebrity, B) };
        var merged = FeedMerger.MergeWindow([push, celeb], window: 4);
        Assert.Equal(4, merged.Count);
        Assert.True(merged.Zip(merged.Skip(1)).All(p => p.First.CreatedAt >= p.Second.CreatedAt));
        Assert.Equal(CandidateSource.Celebrity, merged[1].Source);
    }

    [Fact]
    public void DeduplicatesAndPrefersPushOverPull()
    {
        var shared = C(3, CandidateSource.Pull);
        var pushed = shared with { Source = CandidateSource.Push };
        var merged = FeedMerger.MergeWindow([[shared], [pushed]], 10);
        Assert.Single(merged);
        Assert.Equal(CandidateSource.Push, merged[0].Source);
    }

    [Fact]
    public void CursorExcludesBoundaryAndNewerItems_NoDuplicatesAcrossPages()
    {
        var all = Enumerable.Range(0, 50).Select(i => C(i, i % 3 == 0 ? CandidateSource.Celebrity : CandidateSource.Push)).ToList();
        var seen = new HashSet<Guid>();
        DateTimeOffset? before = null; Guid? beforeId = null;
        for (var page = 0; page < 10; page++)
        {
            var window = FeedMerger.MergeWindow([all], 7, before, beforeId);
            if (window.Count == 0) break;
            foreach (var w in window) Assert.True(seen.Add(w.PostId), "item returned twice");
            before = window[^1].CreatedAt; beforeId = window[^1].PostId;
        }
        Assert.Equal(50, seen.Count);
    }

    [Fact]
    public void NewPostsArrivingAtTopDoNotShiftLaterPages()
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var items = Enumerable.Range(1, 20).Select(i => C(i, CandidateSource.Push, now: now)).ToList();
        var first = FeedMerger.MergeWindow([items], 5);
        var cursorAt = first[^1].CreatedAt; var cursorId = first[^1].PostId;
        var withNew = items.Concat(Enumerable.Range(0, 3).Select(i => C(-i - 1, CandidateSource.Push, now: now))).ToList();
        var second = FeedMerger.MergeWindow([withNew], 5, cursorAt, cursorId);
        var secondWithout = FeedMerger.MergeWindow([items], 5, cursorAt, cursorId);
        Assert.Equal(secondWithout.Select(x => x.PostId), second.Select(x => x.PostId));
    }
}

public class VisibilityRulesTests
{
    private static readonly Guid Viewer = Guid.NewGuid(), Author = Guid.NewGuid();
    private static VisibilityRules.PostView Post(string status = "Published", bool blocked = false) => new(Guid.NewGuid(), Author, status, blocked);

    [Fact] public void PublishedPublicFollowedIsVisible() => Assert.Null(VisibilityRules.RejectReason(Viewer, Post(), new(Author, false), true, false));
    [Fact] public void DeletedIsNeverVisible() => Assert.Equal("status:Deleted", VisibilityRules.RejectReason(Viewer, Post("Deleted"), new(Author, false), true, false));
    [Fact] public void ModeratedIsNeverVisibleEvenToFollowers() => Assert.Equal("moderated", VisibilityRules.RejectReason(Viewer, Post(blocked: true), new(Author, false), true, false));
    [Fact] public void BlockedRelationshipHides() => Assert.Equal("blocked", VisibilityRules.RejectReason(Viewer, Post(), new(Author, false), true, true));
    [Fact] public void PrivateAuthorRequiresFollow() => Assert.Equal("private", VisibilityRules.RejectReason(Viewer, Post(), new(Author, true), false, false));
    [Fact] public void StalePushedRowAfterUnfollowIsFiltered() => Assert.Equal("not-following", VisibilityRules.RejectReason(Viewer, Post(), new(Author, false), false, false));
    [Fact] public void AuthorSeesOwnPostEvenIfPrivate() =>
        Assert.Null(VisibilityRules.RejectReason(Author, Post(), new(Author, true), false, false));
}

public class CelebrityClassifierTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly CelebrityClassifier _c = new(new CelebrityPolicyOptions());

    [Fact]
    public void PromotesThroughGracePeriodThenBecomesCelebrity()
    {
        var stats = new AuthorStats(12_000, 1, 0.3, 0);
        var d1 = _c.Evaluate(CelebrityState.Regular, stats, T0, T0);
        Assert.Equal(CelebrityState.Promoting, d1.Target);
        Assert.Equal(CelebrityState.Promoting, _c.Evaluate(CelebrityState.Promoting, stats, T0, T0.AddSeconds(30)).Target);
        Assert.Equal(CelebrityState.Celebrity, _c.Evaluate(CelebrityState.Promoting, stats, T0, T0.AddSeconds(91)).Target);
    }

    [Fact]
    public void HysteresisPreventsFlappingBetweenExitAndEnterThresholds()
    {
        var between = new AuthorStats(9_000, 1, 0.3, 0);
        Assert.Equal(CelebrityState.Regular, _c.Evaluate(CelebrityState.Regular, between, T0, T0).Target);
        Assert.Equal(CelebrityState.Celebrity, _c.Evaluate(CelebrityState.Celebrity, between, T0, T0.AddDays(1)).Target);
        Assert.Equal(CelebrityState.Demoting, _c.Evaluate(CelebrityState.Celebrity, new AuthorStats(7_000, 1, 0.3, 0), T0, T0.AddDays(1)).Target);
    }

    [Fact]
    public void FrequentPosterOverWriteBudgetIsPromotedBelowFollowerThreshold()
    {
        // 5,000 followers * 0.9 active * 50 posts/day = 225,000 rows/day > 200,000 budget.
        var d = _c.Evaluate(CelebrityState.Regular, new AuthorStats(5_000, 50, 0.9, 0), T0, T0);
        Assert.Equal(CelebrityState.Promoting, d.Target);
        Assert.Contains("budget", d.Reason);
    }

    [Fact]
    public void QueuePressureLowersThresholds()
    {
        var stats = new AuthorStats(6_000, 1, 0.1, FanOutQueueLagMs: 60_000);
        Assert.Equal(CelebrityState.Promoting, _c.Evaluate(CelebrityState.Regular, stats, T0, T0).Target);
        Assert.Equal(CelebrityState.Regular, _c.Evaluate(CelebrityState.Regular, stats with { FanOutQueueLagMs = 0 }, T0, T0).Target);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(50_000, 1)]
    [InlineData(50_001, 2)]
    [InlineData(1_000_000, 32)]
    [InlineData(100_000_000, 2048)]
    [InlineData(1_000_000_000, 4096)]
    public void FollowerBucketsArePowersOfTwoAndCapped(long followers, int expected) =>
        Assert.Equal(expected, CelebrityClassifier.FollowerBucketsFor(followers));

    [Fact]
    public void FansOutAndPulledFlagsCoverTransitionsWithoutGaps()
    {
        // During Promoting/Demoting posts are both pushed and pulled, so no follower can miss a post.
        foreach (var s in Enum.GetValues<CelebrityState>())
            Assert.True(s.FansOut() || s.IsPulled());
        Assert.True(CelebrityState.Promoting.FansOut() && CelebrityState.Promoting.IsPulled());
        Assert.True(CelebrityState.Demoting.FansOut() && CelebrityState.Demoting.IsPulled());
        Assert.False(CelebrityState.Celebrity.FansOut());
        Assert.False(CelebrityState.Regular.IsPulled());
    }
}

public class RankingTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static RankingCandidate Cand(int hoursAgo, long likes = 0, Guid? author = null, string kind = "Image") =>
        new(Guid.NewGuid(), author ?? Guid.NewGuid(), Now.AddHours(-hoursAgo), likes, 0, kind);

    [Fact]
    public void ChronologicalOrdersByTime()
    {
        var c = new[] { Cand(5), Cand(1), Cand(3) };
        var r = new ChronologicalRanking().Rank(c, ViewerFeatures.Empty, Now);
        Assert.Equal(new[] { c[1].PostId, c[2].PostId, c[0].PostId }, r.Select(x => x.PostId));
    }

    [Fact]
    public void WeightedPrefersEngagementAndAffinityAtSimilarAge()
    {
        var friend = Guid.NewGuid();
        var plain = Cand(2);
        var popular = Cand(2, likes: 5_000);
        var close = Cand(2, author: friend);
        var features = new ViewerFeatures(new Dictionary<Guid, double> { [friend] = 5 }, new Dictionary<string, double>());
        var w = new WeightedRanking(new WeightedRankingOptions());
        Assert.True(w.Score(popular, features, Now) > w.Score(plain, features, Now));
        Assert.True(w.Score(close, features, Now) > w.Score(plain, features, Now));
    }

    [Fact]
    public void WeightedDecaysOldContent()
    {
        var w = new WeightedRanking(new WeightedRankingOptions());
        Assert.True(w.Score(Cand(1, likes: 10), ViewerFeatures.Empty, Now) > w.Score(Cand(72, likes: 10), ViewerFeatures.Empty, Now));
    }

    [Fact]
    public void RankingIsDeterministic()
    {
        var c = Enumerable.Range(0, 30).Select(i => Cand(i % 7, likes: i * 3)).ToList();
        var w = new WeightedRanking(new WeightedRankingOptions());
        Assert.Equal(w.Rank(c, ViewerFeatures.Empty, Now), w.Rank(c, ViewerFeatures.Empty, Now));
    }
}

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Cassandra;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Instagram.Feed.Core;
using Instagram.Social.Data;
using Microsoft.Extensions.Options;

namespace Instagram.Feed.Api;

/// <summary>
/// Feed read path.
///  1. Candidates: push stream (Redis ZSET -> Cassandra feed_by_viewer) and/or pull stream
///     (celebrity recent posts for Hybrid; every followee's timeline for Pull).
///  2. Merge newest-first, de-duplicate, cut a chronological window (stable cursor).
///  3. Visibility (ALWAYS re-evaluated, after any cache): status, block, follow/privacy.
///  4. Ranking within the window (gRPC, deadline) with chronological fallback.
///  5. Hydrate to DTOs with CDN URLs.
/// </summary>
public sealed class FeedService(
    FeedCache feedCache, FeedRepository feeds, PostRepository posts, GraphRepository graph, CelebrityDirectory celebrities,
    TieredCache cache, FeedRuntimeConfig runtime, RankingClient ranking, PostViewBuilder views, IOptions<FeedOptions> options)
{
    private static readonly Histogram<double> FeedMs = Telemetry.Meter.CreateHistogram<double>("ig_feed_latency_ms", "ms");
    private static readonly Histogram<double> MergeMs = Telemetry.Meter.CreateHistogram<double>("ig_feed_celebrity_merge_ms", "ms");
    private static readonly Counter<long> Filtered = Telemetry.Meter.CreateCounter<long>("ig_feed_filtered_total");
    private static readonly Counter<long> FirstPageHits = Telemetry.Meter.CreateCounter<long>("ig_feed_first_page_cache_total");
    private static readonly Counter<long> PushSource = Telemetry.Meter.CreateCounter<long>("ig_feed_push_source_total");
    private static readonly CachePolicy FollowingPolicy = new() { L1Ttl = TimeSpan.FromSeconds(10), L2Ttl = TimeSpan.FromMinutes(5) };
    private static readonly CachePolicy CelebrityPolicy = new() { L1Ttl = TimeSpan.FromSeconds(3), L2Ttl = TimeSpan.FromSeconds(60) };
    private static readonly CachePolicy PostPolicy = new() { L1Ttl = TimeSpan.FromSeconds(5), L2Ttl = TimeSpan.FromMinutes(10), NegativeTtl = TimeSpan.FromSeconds(5) };
    private static readonly TimeSpan MergeBudget = TimeSpan.FromMilliseconds(250);

    private FeedOptions O => options.Value;

    public async Task<FeedPageDto> GetAsync(Guid viewer, string? cursor, int? limit, CancellationToken ct)
    {
        var total = Stopwatch.GetTimestamp();
        var (strategy, visibility, rankingEnabled) = await runtime.GetAsync();
        var pageSize = Math.Clamp(limit ?? O.PageSize, 1, O.MaxPageSize);
        var notes = new List<string>();
        bool degraded = false, cacheHit = false;
        double candidateMs = 0, mergeMs = 0, hydrateMs = 0, rankMs = 0;
        int pushCount = 0, pullCount = 0, filteredCount = 0;

        Guid? before = null;
        if (cursor is not null)
        {
            if (!FeedCursor.TryDecode(cursor, out var c)) throw new BadHttpRequestException("invalid cursor");
            before = c.BeforePostId;
        }

        // Authoritative relationship data for visibility. Strict mode reads Cassandra at LOCAL_QUORUM.
        var followingTask = visibility == VisibilityMode.Strict
            ? graph.GetFollowingAsync(viewer)
            : cache.GetOrCreateAsync($"following:{viewer:N}", async _ => (await graph.GetFollowingAsync(viewer)).ToList(), FollowingPolicy, ct).ContinueWith(t => (IReadOnlyList<Guid>)(t.Result ?? []), ct);
        var blockedTask = graph.GetBlockedSetAsync(viewer);
        var following = await followingTask;
        var blocked = await blockedTask;
        var followSet = following.ToHashSet();

        var visible = new List<Post>();
        IReadOnlyList<FeedCandidate> window = [];
        Guid? windowEnd = before;
        var exhausted = false;
        for (var iteration = 0; iteration < O.MaxFillIterations && visible.Count < pageSize; iteration++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var streams = new List<IEnumerable<FeedCandidate>>();
            IReadOnlyList<FeedCandidate>? cachedWindow = null;
            if (windowEnd is null && iteration == 0)
                cachedWindow = await ReadFirstPageAsync(viewer, strategy);
            if (cachedWindow is not null)
            {
                cacheHit = true;
                FirstPageHits.Add(1, new KeyValuePair<string, object?>("result", "hit"));
                window = cachedWindow;
            }
            else
            {
                if (windowEnd is null && iteration == 0) FirstPageHits.Add(1, new KeyValuePair<string, object?>("result", "miss"));
                if (strategy != FeedStrategy.Pull)
                {
                    var (push, wasDegraded) = await PushCandidatesAsync(viewer, windowEnd, pageSize);
                    degraded |= wasDegraded;
                    if (wasDegraded) notes.Add("redis-unavailable: push feed read from Cassandra");
                    pushCount += push.Count;
                    streams.Add(push);
                }
                var tm = Stopwatch.GetTimestamp();
                var pull = strategy switch
                {
                    FeedStrategy.Pull => await PullAllAsync(viewer, following, windowEnd, notes),
                    FeedStrategy.Hybrid => await PullCelebritiesAsync(following, windowEnd, notes),
                    _ => []
                };
                var m = Telemetry.ElapsedMs(tm);
                mergeMs += m;
                MergeMs.Record(m, new KeyValuePair<string, object?>("strategy", strategy.ToString()));
                pullCount += pull.Count;
                streams.Add(pull);
                var beforeTime = windowEnd is { } we ? Buckets.TimeOf(we) : (DateTimeOffset?)null;
                window = FeedMerger.MergeWindow(streams, pageSize, beforeTime, windowEnd);
                if (windowEnd is null && iteration == 0 && window.Count > 0) await WriteFirstPageAsync(viewer, strategy, window);
            }
            candidateMs += Telemetry.ElapsedMs(t0);
            if (window.Count == 0) { exhausted = true; break; }

            // ---- visibility: never trust cached candidates or cached post bodies for status/privacy
            var th = Stopwatch.GetTimestamp();
            var loaded = await LoadPostsAsync(window.Select(w => w.PostId).ToList(), visibility, ct);
            foreach (var c in window)
            {
                if (!loaded.TryGetValue(c.PostId, out var post)) { Reject("missing"); continue; }
                var follows = post.AuthorId == viewer || followSet.Contains(post.AuthorId);
                var reason = VisibilityRules.RejectReason(viewer,
                    new VisibilityRules.PostView(post.PostId, post.AuthorId, post.Status, MediaBlocked: false),
                    new VisibilityRules.AuthorView(post.AuthorId, post.AuthorPrivate), follows, blocked.Contains(post.AuthorId));
                if (reason is null) visible.Add(post); else Reject(reason);
            }
            hydrateMs += Telemetry.ElapsedMs(th);
            windowEnd = window[^1].PostId;
            if (window.Count < pageSize) { exhausted = true; break; }
        }

        // ---- ranking within the window; chronological fallback keeps the feed available
        var ordered = visible.OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.PostId).ToList();
        var dtos = await views.BuildAsync(ordered, viewer, ct);
        var scores = dtos.ToDictionary(d => d.PostId, d => (double)d.CreatedAt.ToUnixTimeMilliseconds());
        var rankingName = "chronological";
        var fallback = false;
        if (rankingEnabled && dtos.Count > 1)
        {
            var tr = Stopwatch.GetTimestamp();
            var (ranked, reason) = await ranking.RankAsync(viewer, dtos.Select(d => new RankingCandidate(d.PostId, d.AuthorId, d.CreatedAt, d.LikeCount, d.CommentCount,
                d.Media.FirstOrDefault()?.Kind.ToString() ?? "Image")).ToList(), ct);
            rankMs = Telemetry.ElapsedMs(tr);
            if (ranked is not null) { rankingName = reason; foreach (var (id, s) in ranked) scores[id] = s; }
            else { fallback = true; degraded = true; notes.Add($"ranking unavailable ({reason}): chronological order"); }
        }
        var sources = window.ToDictionary(w => w.PostId, w => w.Source.ToString());
        var items = dtos.OrderByDescending(d => scores[d.PostId])
            .Select(d => new FeedItemDto(d, scores[d.PostId], sources.GetValueOrDefault(d.PostId, "Push"))).ToList();

        var next = exhausted || windowEnd is null ? null : new FeedCursor(windowEnd.Value).Encode();
        var totalMs = Telemetry.ElapsedMs(total);
        FeedMs.Record(totalMs, new("strategy", strategy.ToString()), new("visibility", visibility.ToString()));
        return new FeedPageDto(items, next, new FeedDiagnosticsDto(strategy.ToString(), rankingName, fallback, pushCount, pullCount, filteredCount,
            totalMs, candidateMs, mergeMs, hydrateMs, rankMs, cacheHit, degraded, notes));

        void Reject(string reason) { filteredCount++; Filtered.Add(1, new KeyValuePair<string, object?>("reason", reason.Split(':')[0])); }
    }

    private async Task<(IReadOnlyList<FeedCandidate>, bool Degraded)> PushCandidatesAsync(Guid viewer, Guid? before, int count)
    {
        var cached = await feedCache.ReadAsync(viewer, before, count);
        if (cached is { } c && (c.Entries.Count >= count || c.Complete))
        {
            PushSource.Add(1, new KeyValuePair<string, object?>("source", "redis"));
            return (c.Entries.Select(e => Candidate(e, CandidateSource.Push)).ToList(), false);
        }
        var degraded = !feedCache.IsAvailable;
        PushSource.Add(1, new KeyValuePair<string, object?>("source", degraded ? "cassandra-redis-down" : "cassandra"));
        // Cold (or partial) cache: durable feed from Cassandra, then warm Redis for the next request.
        var rows = await feeds.ReadAsync(viewer, before, before is null ? Math.Max(count, O.RedisFeedLength / 2) : count, O.MaxFeedBuckets);
        if (before is null && cached is null && !degraded)
            await feedCache.PopulateAsync(viewer, rows, complete: rows.Count < O.RedisFeedLength / 2);
        return (rows.Take(count * 2).Select(e => Candidate(e, CandidateSource.Push)).ToList(), degraded);
    }

    /// <summary>Hybrid merge-on-read: recent posts of followed celebrities, shared per author across all viewers (hot keys served from L1).</summary>
    private async Task<IReadOnlyList<FeedCandidate>> PullCelebritiesAsync(IReadOnlyList<Guid> following, Guid? before, List<string> notes)
    {
        var celebs = following.Where(celebrities.IsPulled).Take(O.MaxCelebritiesMerged).ToList();
        if (celebs.Count == 0) return [];
        using var budget = new CancellationTokenSource(MergeBudget);
        var result = new List<FeedCandidate>();
        try
        {
            var lists = await Task.WhenAll(celebs.Select(async a =>
            {
                var ids = await cache.GetOrCreateAsync($"celeb:{a:N}", async _ => (await posts.GetCelebrityRecentAsync(a, O.CelebrityPostsPerAuthor)).ToList(), CelebrityPolicy, budget.Token);
                return (Author: a, Ids: ids ?? []);
            })).WaitAsync(budget.Token);
            foreach (var (author, ids) in lists)
                result.AddRange(ids.Select(id => new FeedCandidate(id, author, Buckets.TimeOf(id), CandidateSource.Celebrity)));
        }
        catch (OperationCanceledException) { notes.Add($"celebrity merge exceeded {MergeBudget.TotalMilliseconds}ms budget: partial results"); }
        return result;
    }

    /// <summary>Pure fan-out-on-read: read every followee's timeline (bounded concurrency + time budget).</summary>
    private async Task<IReadOnlyList<FeedCandidate>> PullAllAsync(Guid viewer, IReadOnlyList<Guid> following, Guid? before, List<string> notes)
    {
        var authors = following.Take(O.PullMaxFollowees).Append(viewer).Distinct().ToList();
        var bag = new System.Collections.Concurrent.ConcurrentBag<FeedCandidate>();
        using var budget = new CancellationTokenSource(MergeBudget * 4);
        try
        {
            await Parallel.ForEachAsync(authors, new ParallelOptions { MaxDegreeOfParallelism = O.PullConcurrency, CancellationToken = budget.Token }, async (a, _) =>
            {
                foreach (var (id, status) in await posts.GetByAuthorAsync(a, before, O.PullPostsPerAuthor, maxBuckets: 2))
                    if (status == PostStatus.Published) bag.Add(new FeedCandidate(id, a, Buckets.TimeOf(id), CandidateSource.Pull));
            });
        }
        catch (OperationCanceledException) { notes.Add("pull exceeded time budget: partial results"); }
        return bag.ToList();
    }

    private async Task<IReadOnlyDictionary<Guid, Post>> LoadPostsAsync(IReadOnlyList<Guid> ids, VisibilityMode mode, CancellationToken ct)
    {
        if (mode == VisibilityMode.Strict) return await posts.GetManyAsync(ids, ConsistencyLevel.LocalQuorum);
        var loaded = await Task.WhenAll(ids.Select(id => cache.GetOrCreateAsync($"post:{id:N}", _ => posts.GetAsync(id, ConsistencyLevel.LocalOne), PostPolicy, ct)));
        return loaded.Where(p => p is not null).ToDictionary(p => p!.PostId, p => p!);
    }

    private async Task<IReadOnlyList<FeedCandidate>?> ReadFirstPageAsync(Guid viewer, FeedStrategy strategy)
    {
        var raw = await feedCache.GetFirstPageAsync(viewer);
        if (!raw.HasValue) return null;
        var page = JsonSerializer.Deserialize<CachedWindow>(raw.ToString(), EventSerializer.Options);
        return page?.Strategy == strategy.ToString() ? page.Items : null;
    }

    private Task WriteFirstPageAsync(Guid viewer, FeedStrategy strategy, IReadOnlyList<FeedCandidate> window) =>
        feedCache.SetFirstPageAsync(viewer, JsonSerializer.Serialize(new CachedWindow(strategy.ToString(), window.ToList()), EventSerializer.Options));

    private static FeedCandidate Candidate(FeedEntry e, CandidateSource s) => new(e.PostId, e.AuthorId, Buckets.TimeOf(e.PostId), s);

    private sealed record CachedWindow(string Strategy, List<FeedCandidate> Items);
}

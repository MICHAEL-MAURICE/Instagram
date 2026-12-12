using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Instagram.LoadGenerator;

/// <summary>Shared state for scenarios: the seeded users, minted tokens and a pool of post ids learned from feed responses.</summary>
public sealed class LoadContext
{
    public required HttpClient Http { get; init; }
    public required TokenMinter Minter { get; init; }
    public required IReadOnlyList<SeedUser> Users { get; init; }
    /// <summary>Viewer activity skew: Zipf over users (a few users are very active). 0 = uniform.</summary>
    public double ActivitySkew { get; init; } = 0.8;
    public int FeedLimit { get; init; } = 20;
    /// <summary>Parse 1 in N feed responses for diagnostics/post ids (parsing every response costs generator CPU).</summary>
    public int SampleEvery { get; init; } = 10;

    private readonly ConcurrentDictionary<Guid, string> _tokens = new();
    private Zipf? _activity;
    public readonly ConcurrentQueue<Guid> PostPool = new();
    public readonly FeedDiagnosticsAggregate Diagnostics = new();
    private long _n;

    public SeedUser PickViewer(Random rng)
    {
        if (ActivitySkew <= 0) return Users[rng.Next(Users.Count)];
        _activity ??= new Zipf(Users.Count, ActivitySkew);
        // Shift by a constant so the most active viewers are not the most-followed authors.
        return Users[(_activity.Next(rng) + Users.Count / 3) % Users.Count];
    }

    public string TokenFor(SeedUser u) => _tokens.GetOrAdd(u.Id, _ => Minter.Mint(u.Id, u.Username));

    public HttpRequestMessage Req(HttpMethod m, string path, SeedUser u, HttpContent? content = null)
    {
        var r = new HttpRequestMessage(m, path) { Content = content };
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TokenFor(u));
        return r;
    }

    public bool ShouldSample() => Interlocked.Increment(ref _n) % SampleEvery == 0;

    public void Learn(JsonNode feed)
    {
        Diagnostics.Add(feed["diagnostics"]);
        foreach (var id in ApiClient.PostIds(feed)) { PostPool.Enqueue(id); }
        while (PostPool.Count > 50_000 && PostPool.TryDequeue(out _)) { }
    }

    public Guid? SomePost(Random rng)
    {
        if (PostPool.IsEmpty) return null;
        // ConcurrentQueue has no random access; rotate one element (cheap, approximately uniform over time).
        if (PostPool.TryDequeue(out var id)) { PostPool.Enqueue(id); return id; }
        return null;
    }
}

public sealed class FeedDiagnosticsAggregate
{
    private long _n, _cacheHit, _fallback, _degraded, _push, _pull;
    private double _total, _rank, _merge, _hydrate, _candidate;
    private readonly ConcurrentDictionary<string, long> _strategies = new();
    public void Add(JsonNode? d)
    {
        if (d is null) return;
        Interlocked.Increment(ref _n);
        if (d["cacheHit"]?.GetValue<bool>() == true) Interlocked.Increment(ref _cacheHit);
        if (d["rankingFallback"]?.GetValue<bool>() == true) Interlocked.Increment(ref _fallback);
        if (d["degraded"]?.GetValue<bool>() == true) Interlocked.Increment(ref _degraded);
        Interlocked.Add(ref _push, d["pushCandidates"]?.GetValue<int>() ?? 0);
        Interlocked.Add(ref _pull, d["pullCandidates"]?.GetValue<int>() ?? 0);
        lock (this)
        {
            _total += d["totalMs"]?.GetValue<double>() ?? 0; _rank += d["rankMs"]?.GetValue<double>() ?? 0;
            _merge += d["celebrityMergeMs"]?.GetValue<double>() ?? 0; _hydrate += d["hydrateMs"]?.GetValue<double>() ?? 0;
            _candidate += d["candidateMs"]?.GetValue<double>() ?? 0;
        }
        _strategies.AddOrUpdate((d["strategy"]?.GetValue<string>() ?? "?") + "/" + (d["ranking"]?.GetValue<string>() ?? "?"), 1, (_, c) => c + 1);
    }
    public object Snapshot()
    {
        var n = Math.Max(1, _n);
        return new
        {
            sampled = _n, cacheHitRatio = Math.Round((double)_cacheHit / n, 4), rankingFallbackRatio = Math.Round((double)_fallback / n, 4),
            degradedRatio = Math.Round((double)_degraded / n, 4), avgPushCandidates = Math.Round((double)_push / n, 1), avgPullCandidates = Math.Round((double)_pull / n, 1),
            avgServerTotalMs = Math.Round(_total / n, 2), avgCandidateMs = Math.Round(_candidate / n, 2), avgCelebrityMergeMs = Math.Round(_merge / n, 2),
            avgHydrateMs = Math.Round(_hydrate / n, 2), avgRankMs = Math.Round(_rank / n, 2), strategies = _strategies.ToDictionary()
        };
    }
}

/// <summary>Home-feed reads only (the dominant request type: ~100:1 read/write).</summary>
public sealed class FeedScenario(LoadContext c) : IScenario
{
    public string Name => "feed";
    public (string, Operation) Next(Random rng)
    {
        var u = c.PickViewer(rng);
        return ("feed", async ct =>
        {
            using var r = await c.Http.SendAsync(c.Req(HttpMethod.Get, $"api/feed?limit={c.FeedLimit}", u), HttpCompletionOption.ResponseContentRead, ct);
            if (r.IsSuccessStatusCode && c.ShouldSample()) c.Learn(JsonNode.Parse(await r.Content.ReadAsStringAsync(ct))!);
            return (int)r.StatusCode;
        });
    }
}

/// <summary>Mixed traffic: feed reads, likes, comments, profile and post views. Mix is configurable.</summary>
public sealed class MixedScenario(LoadContext c, double feed = 0.80, double like = 0.10, double comment = 0.02, double profile = 0.05) : IScenario
{
    private readonly FeedScenario _feed = new(c);
    public string Name => "mixed";
    public (string, Operation) Next(Random rng)
    {
        var x = rng.NextDouble();
        var post = c.SomePost(rng);
        if (x < feed || post is null) return _feed.Next(rng);
        var u = c.PickViewer(rng);
        if (x < feed + like)
            return ("like", async ct => { using var r = await c.Http.SendAsync(c.Req(HttpMethod.Post, $"api/posts/{post}/likes", u), ct); return (int)r.StatusCode; });
        if (x < feed + like + comment)
            return ("comment", async ct =>
            {
                using var r = await c.Http.SendAsync(c.Req(HttpMethod.Post, $"api/posts/{post}/comments", u, JsonContent.Create(new { body = "load test comment" })), ct);
                return (int)r.StatusCode;
            });
        if (x < feed + like + comment + profile)
        {
            var target = c.Users[rng.Next(c.Users.Count)];
            return ("profile", async ct => { using var r = await c.Http.SendAsync(c.Req(HttpMethod.Get, $"api/users/{target.Id}", u), ct); return (int)r.StatusCode; });
        }
        return ("post", async ct => { using var r = await c.Http.SendAsync(c.Req(HttpMethod.Get, $"api/posts/{post}", u), ct); return (int)r.StatusCode; });
    }
}

/// <summary>Full resumable-upload flows (initiate + N chunk PUTs + complete) of a fixed file; one arrival = one upload.</summary>
public sealed class UploadScenario(LoadContext c, byte[] file, string contentType, int parallelChunks) : IScenario
{
    public string Name => parallelChunks > 1 ? $"upload-parallel{parallelChunks}" : "upload-sequential";
    public (string, Operation) Next(Random rng)
    {
        var u = c.PickViewer(rng);
        return ("upload", async ct =>
        {
            var api = new ApiClient(c.Http, c.TokenFor(u));
            await api.UploadAsync(file, "load.jpg", contentType, parallelChunks, ct);
            return 200;
        });
    }
}

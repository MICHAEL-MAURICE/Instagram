using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Cassandra;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.Contracts;
using Instagram.Feed.Core;
using Instagram.Social.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Instagram.LoadGenerator;

public sealed record SeedOptions
{
    public int Users { get; init; } = 10_000;
    /// <summary>Zipf exponent of followee popularity (in-degree skew). ~1.0–1.2 matches observed social graphs.</summary>
    public double ZipfS { get; init; } = 1.1;
    /// <summary>Mean follows per (physical) user, exponentially distributed, capped at the product limit.</summary>
    public int MeanFollows { get; init; } = 50;
    public int Celebrities { get; init; } = 3;
    /// <summary>Logical follower count per celebrity. Followers beyond the physical users are "phantom" rows:
    /// they exist in followers_by_user (so fan-out cost is real) but never issue requests.</summary>
    public int CelebrityFollowers { get; init; } = 50_000;
    /// <summary>If false celebrities are seeded as Regular so the classifier can be observed promoting them.</summary>
    public bool MarkCelebrities { get; init; } = true;
    public int PostsPerUser { get; init; } = 2;
    public int CelebrityPosts { get; init; } = 10;
    /// <summary>Also write push rows for celebrity posts to physical followers (lets the pure-push read path be compared fairly).</summary>
    public bool PushCelebrityRows { get; init; } = true;
    public Guid? MediaId { get; init; }
    public int Parallelism { get; init; } = 128;
    public int Seed { get; init; } = 42;
    public string Prefix { get; init; } = "lt";
}

public sealed record SeedUser(Guid Id, string Username, int Followees, long Followers, bool Celebrity);

public sealed record SeedManifest(
    string RunId, DateTimeOffset CreatedAt, SeedOptions Options, IReadOnlyList<SeedUser> Users, IReadOnlyList<Guid> Celebrities,
    long PhysicalEdges, long PhantomEdges, long Posts, long PushRows, IReadOnlyDictionary<string, double> PhaseSeconds,
    IReadOnlyList<Guid> SampleRegularAuthors, IReadOnlyDictionary<Guid, List<Guid>> FollowerSamples)
{
    public static SeedManifest Load(string path) => JsonSerializer.Deserialize<SeedManifest>(File.ReadAllText(path), LgJson.Options)!;
    public void Save(string path) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!); File.WriteAllText(path, JsonSerializer.Serialize(this, LgJson.Options)); }
}

/// <summary>
/// Writes a synthetic social graph straight into the Social.Data keyspace through the same repositories
/// the services use (so row layout and bucketing are identical), bypassing the event pipeline. Seeding
/// 10^4–10^5 users locally is feasible; billions are not — results are labelled with the seeded size.
/// </summary>
public sealed class Seeder(IServiceProvider sp, SeedOptions o, Action<string> log)
{
    private readonly UserRepository _users = sp.GetRequiredService<UserRepository>();
    private readonly GraphRepository _graph = sp.GetRequiredService<GraphRepository>();
    private readonly PostRepository _posts = sp.GetRequiredService<PostRepository>();
    private readonly FeedRepository _feed = sp.GetRequiredService<FeedRepository>();
    private readonly MediaRepository _media = sp.GetRequiredService<MediaRepository>();

    public async Task<SeedManifest> RunAsync(CancellationToken ct)
    {
        var phases = new Dictionary<string, double>();
        var sw = Stopwatch.StartNew();
        var rng = new Random(o.Seed);
        var runId = $"{o.Prefix}{DateTimeOffset.UtcNow:MMddHHmm}";
        var ids = Enumerable.Range(0, o.Users).Select(_ => Guid.CreateVersion7()).ToArray();
        var names = Enumerable.Range(0, o.Users).Select(i => $"{runId}_{i}").ToArray();
        var celebs = new HashSet<int>(Enumerable.Range(0, Math.Min(o.Celebrities, o.Users)));   // popularity ranks 0..K-1

        // ---- graph (in memory first: buckets depend on final follower counts)
        var zipf = new Zipf(o.Users, o.ZipfS);
        var following = new List<int>[o.Users];
        var followerCount = new long[o.Users];
        for (var u = 0; u < o.Users; u++)
        {
            var k = Math.Clamp((int)Math.Round(-o.MeanFollows * Math.Log(1 - rng.NextDouble())), 1, Math.Min(GraphRepository.MaxFollowing, o.Users - 1));
            var set = new HashSet<int>();
            var guard = 0;
            while (set.Count < k && guard++ < k * 20) { var f = zipf.Next(rng); if (f != u) set.Add(f); }
            following[u] = [.. set];
            foreach (var f in set) followerCount[f]++;
        }
        var phantomPerCeleb = celebs.ToDictionary(c => c, c => Math.Max(0, o.CelebrityFollowers - followerCount[c]));
        var buckets = new int[o.Users];
        for (var u = 0; u < o.Users; u++)
            buckets[u] = CelebrityClassifier.FollowerBucketsFor(followerCount[u] + (phantomPerCeleb.TryGetValue(u, out var p) ? p : 0));
        phases["graph_generation"] = Lap(sw);
        log($"graph: {following.Sum(f => f.Count):N0} physical edges, {phantomPerCeleb.Values.Sum():N0} phantom edges, max in-degree {followerCount.Max():N0}");

        // ---- users
        var since = DateTimeOffset.UtcNow.AddDays(-1);
        await ForAsync(o.Users, async u =>
        {
            await _users.CreateAsync(ids[u], names[u], names[u], since.AddDays(-30));
            if (buckets[u] > 1) await _users.SetFollowerBucketsAsync(ids[u], buckets[u]);
        }, ct);
        phases["users"] = Lap(sw);
        log($"users: {o.Users:N0} in {phases["users"]:F1}s");

        // ---- edges (physical) and counters
        long edges = 0;
        var pairs = Enumerable.Range(0, o.Users).SelectMany(u => following[u].Select(f => (u, f))).ToArray();
        await ForAsync(pairs.Length, async i =>
        {
            var (u, f) = pairs[i];
            await _graph.SeedFollowAsync(ids[u], ids[f], buckets[f], since.AddDays(-Random.Shared.Next(1, 30)));
            Interlocked.Increment(ref edges);
        }, ct);
        await ForAsync(o.Users, async u =>
        {
            if (following[u].Count > 0) await _users.IncrementAsync(ids[u], "following", following[u].Count);
            var fc = followerCount[u] + (phantomPerCeleb.TryGetValue(u, out var ph) ? ph : 0);
            if (fc > 0) await _users.IncrementAsync(ids[u], "followers", fc);
        }, ct);
        // Celebrity state is written only after the follower counters: the live classifier (fan-out worker)
        // re-evaluates celebrities every 15 s and would correctly demote an account whose counter still reads 0.
        if (o.MarkCelebrities) foreach (var c in celebs) await _users.SetCelebrityStateAsync(ids[c], CelebrityState.Celebrity, since);
        phases["edges"] = Lap(sw);
        log($"edges: {edges:N0} in {phases["edges"]:F1}s ({edges / Math.Max(phases["edges"], 0.001):N0}/s)");

        // ---- phantom followers of celebrities (logical audience)
        long phantom = 0;
        foreach (var (c, count) in phantomPerCeleb)
        {
            await ForAsync((int)count, async _ =>
            {
                await _graph.SeedFollowAsync(Guid.CreateVersion7(), ids[c], buckets[c], since.AddDays(-10));
                Interlocked.Increment(ref phantom);
            }, ct);
        }
        phases["phantom_edges"] = Lap(sw);
        log($"phantom edges: {phantom:N0} in {phases["phantom_edges"]:F1}s");

        // ---- posts + push rows
        IReadOnlyList<StoredMedia> media = [];
        if (o.MediaId is { } mid && await _media.GetAsync(mid) is { } m)
            media = [new StoredMedia(m.MediaId, m.Kind, m.Width, m.Height, m.DurationMs, m.Variants)];
        var followers = new List<int>[o.Users];
        for (var u = 0; u < o.Users; u++) followers[u] = [];
        for (var u = 0; u < o.Users; u++) foreach (var f in following[u]) followers[f].Add(u);

        long posts = 0, rows = 0;
        await ForAsync(o.Users, async u =>
        {
            var celeb = celebs.Contains(u);
            var n = celeb ? o.CelebrityPosts : o.PostsPerUser;
            for (var j = 0; j < n; j++)
            {
                var at = DateTimeOffset.UtcNow.AddMinutes(-Random.Shared.Next(5, 3 * 24 * 60));
                var post = new Post(Buckets.NewTimeUuid(at), ids[u], $"seed post {j} by {names[u]}", media.Select(x => x.MediaId).ToList(), media, PostStatus.Published, false, at);
                await _posts.SeedPublishedAsync(post, celeb && o.MarkCelebrities);
                Interlocked.Increment(ref posts);
                if (celeb && !o.PushCelebrityRows) continue;
                foreach (var v in followers[u])
                {
                    await _feed.InsertAsync(ids[v], post.PostId, ids[u], ConsistencyLevel.LocalOne);
                    Interlocked.Increment(ref rows);
                }
            }
            if (n > 0) await _users.IncrementAsync(ids[u], "posts", n);
        }, ct);
        phases["posts_and_push_rows"] = Lap(sw);
        log($"posts: {posts:N0}, push rows: {rows:N0} in {phases["posts_and_push_rows"]:F1}s");

        var users = Enumerable.Range(0, o.Users).Select(u => new SeedUser(ids[u], names[u], following[u].Count,
            followerCount[u] + (phantomPerCeleb.TryGetValue(u, out var ph) ? ph : 0), celebs.Contains(u))).ToList();
        // Regular authors near the 99th-percentile in-degree (non-trivial fan-out) for the publish experiments.
        var regular = Enumerable.Range(0, o.Users).Where(u => !celebs.Contains(u) && followers[u].Count > 0)
            .OrderByDescending(u => followers[u].Count).Skip(Math.Max(0, o.Users / 100 - 2)).Take(5).ToList();
        var samples = celebs.Concat(regular).ToDictionary(u => ids[u], u => followers[u].Take(200).Select(v => ids[v]).ToList());
        return new SeedManifest(runId, DateTimeOffset.UtcNow, o, users, celebs.Select(c => ids[c]).ToList(), edges, phantom, posts, rows, phases,
            regular.Select(u => ids[u]).ToList(), samples);
    }

    private async Task ForAsync(int count, Func<int, Task> body, CancellationToken ct)
    {
        var errors = new ConcurrentBag<Exception>();
        await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = o.Parallelism, CancellationToken = ct }, async (i, _) =>
        {
            for (var attempt = 1; ; attempt++)
            {
                try { await body(i); return; }
                catch (Exception ex) when (attempt < 5 && ex is OperationTimedOutException or WriteTimeoutException or NoHostAvailableException or ReadTimeoutException)
                { await Task.Delay(100 * attempt, _); }
                catch (Exception ex) { errors.Add(ex); return; }
            }
        });
        if (!errors.IsEmpty) throw new AggregateException($"{errors.Count} seed operations failed", errors.Take(5));
    }

    private static double Lap(Stopwatch sw) { var s = sw.Elapsed.TotalSeconds; sw.Restart(); return s; }
}

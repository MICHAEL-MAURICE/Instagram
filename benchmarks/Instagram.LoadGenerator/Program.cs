using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Instagram.LoadGenerator;
using Instagram.Social.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Instagram load generator.
//   seed   : write a synthetic Zipf social graph (+ celebrities with large logical audiences) into Cassandra
//   run    : open-model constant-arrival-rate run (feed | mixed | upload), optional spike / cold cache
//   ramp   : step through rates (e.g. 100,1000,5000,10000) and report maximum sustainable throughput
//   fanout : publish as celebrity / regular author under Push, Pull, Hybrid and measure write amplification + visibility
//   config : change the runtime feed strategy / visibility / ranking (admin token minted from local .env)
var a = Args.Parse(args);
var cmd = args.FirstOrDefault() ?? "help";
var repo = a.Get("repo", FindRepoRoot());
var envFile = a.Get("env", Path.Combine(repo, ".env"));
var outDir = a.Get("out", Path.Combine(repo, "benchmarks", "Results", DateTime.UtcNow.ToString("yyyy-MM-dd")));
var gateway = a.Get("gateway", "http://localhost:8080");
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
void Log(string m) => Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] {m}");

switch (cmd)
{
    case "seed": await SeedAsync(); break;
    case "run": await RunCmdAsync(); break;
    case "ramp": await RampAsync(); break;
    case "fanout": await FanoutAsync(); break;
    case "config": await ConfigAsync(); break;
    case "mark-celebrities": await MarkCelebritiesAsync(); break;
    default:
        Console.WriteLine("usage: loadgen seed|run|ramp|fanout|config [--key value ...]  (see benchmarks/README.md)");
        break;
}

async Task<ServiceProvider> SocialDataAsync()
{
    var cassandra = a.Get("cassandra", await Sys.ContainerIpAsync("instagram-cassandra-1") ?? "localhost");
    var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Cassandra:ContactPoints:0"] = cassandra, ["Cassandra:ApplySchema"] = "false", ["Cassandra:ReadTimeoutMs"] = "12000"
    }).Build();
    var services = new ServiceCollection()
        .AddLogging(l => l.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning))
        .AddSingleton<IConfiguration>(cfg)
        .AddSingleton<IHostEnvironment>(new LgHostEnvironment());
    services.AddSocialData(cfg);
    return services.BuildServiceProvider();
}

async Task MarkCelebritiesAsync()
{
    // Re-applies Celebrity state to the manifest's celebrities (e.g. after the classifier demoted them).
    var m = SeedManifest.Load(a.Get("manifest", Path.Combine(repo, "benchmarks", "Results", "seed-manifest.json")));
    await using var sp = await SocialDataAsync();
    var users = sp.GetRequiredService<UserRepository>();
    var state = Enum.Parse<Instagram.Contracts.CelebrityState>(a.Get("state", "Celebrity"));
    foreach (var c in m.Celebrities) await users.SetCelebrityStateAsync(c, state, DateTimeOffset.UtcNow.AddDays(-1));
    Log($"{m.Celebrities.Count} accounts -> {state} (directories refresh within 10 s)");
}

async Task SeedAsync()
{
    await using var sp = await SocialDataAsync();
    var o = new SeedOptions
    {
        Users = a.Int("users", 10_000), ZipfS = a.Double("zipf", 1.1), MeanFollows = a.Int("follows", 50), Celebrities = a.Int("celebrities", 3),
        CelebrityFollowers = a.Int("celebrity-followers", 50_000), MarkCelebrities = a.Bool("mark-celebrities", true),
        PostsPerUser = a.Int("posts", 2), CelebrityPosts = a.Int("celebrity-posts", 10), PushCelebrityRows = a.Bool("push-celebrity-rows", true),
        MediaId = a.Has("media-id") ? Guid.Parse(a.Get("media-id", "")) : null, Parallelism = a.Int("parallelism", 128), Prefix = a.Get("prefix", "lt")
    };
    Log($"seeding: {JsonSerializer.Serialize(o)}");
    var sw = Stopwatch.StartNew();
    var m = await new Seeder(sp, o, Log).RunAsync(cts.Token);
    var path = a.Get("manifest", Path.Combine(repo, "benchmarks", "Results", "seed-manifest.json"));
    m.Save(path);
    Log($"seed done in {sw.Elapsed.TotalSeconds:F0}s -> {path}");
}

LoadContext Context(SeedManifest m, HttpClient http) => new()
{
    Http = http, Minter = TokenMinter.FromDotEnv(envFile), Users = m.Users, ActivitySkew = a.Double("activity-skew", 0.8),
    FeedLimit = a.Int("limit", 20), SampleEvery = a.Int("sample-every", 10)
};

IScenario Scenario(string name, LoadContext ctx) => name switch
{
    "feed" => new FeedScenario(ctx),
    "mixed" => new MixedScenario(ctx, a.Double("mix-feed", 0.80), a.Double("mix-like", 0.10), a.Double("mix-comment", 0.02), a.Double("mix-profile", 0.05)),
    "upload" => new UploadScenario(ctx, File.ReadAllBytes(a.Get("upload-file", Path.Combine(repo, "benchmarks", "Scenarios", "sample.jpg"))),
        a.Get("upload-type", "image/jpeg"), a.Int("parallel-chunks", 4)),
    _ => throw new ArgumentException($"unknown scenario {name}")
};

async Task<object> SnapshotConfigAsync(HttpClient http)
{
    try
    {
        var admin = new ApiClient(http, TokenMinter.FromDotEnv(envFile).Mint(Guid.NewGuid(), "loadgen-admin", admin: true));
        return (object?)await admin.GetJsonAsync("api/feed/admin/config") ?? "n/a";
    }
    catch (Exception e) { return "unavailable: " + e.Message; }
}

async Task ColdCacheAsync()
{
    // Cold = empty Redis + fresh process-local caches (L1) in the read path.
    var pass = File.ReadLines(envFile).First(l => l.StartsWith("REDIS_PASSWORD=")).Split('=', 2)[1];
    Log("cold cache: FLUSHALL redis, restarting feed-api and social-api");
    await Sys.RunAsync("docker", $"exec instagram-redis-1 redis-cli -a {pass} --no-auth-warning FLUSHALL");
    await Sys.RunAsync("docker", "restart instagram-feed-api-1 instagram-social-api-1", 120_000);
    for (var i = 0; i < 90; i++)
    {
        var s = await Sys.RunAsync("docker", "inspect -f {{.State.Health.Status}} instagram-feed-api-1 instagram-social-api-1");
        if (s.Split('\n', StringSplitOptions.RemoveEmptyEntries).All(x => x.Trim() == "healthy")) break;
        await Task.Delay(1000);
    }
    await Task.Delay(3000);
}

async Task<RunResult> OneRunAsync(string scenarioName, IReadOnlyList<Phase> phases, string label, SeedManifest m, HttpClient http, bool warm, bool cold)
{
    var ctx = Context(m, http);
    var scenario = Scenario(scenarioName, ctx);
    if (cold) await ColdCacheAsync();
    if (warm && !cold)
    {
        var warmRate = Math.Min(phases.Max(p => p.Rate), a.Double("warmup-rate", 300));
        Log($"warm-up {a.Int("warmup", 10)}s at {warmRate}/s (not recorded)");
        await new OpenModelRunner(scenario).RunAsync([new Phase(warmRate, TimeSpan.FromSeconds(a.Int("warmup", 10)), "warmup")], "warmup", cts.Token);
    }
    else if (scenarioName == "mixed")
    {
        // mixed needs a pool of real post ids: prime it with a few feed reads
        await new OpenModelRunner(new FeedScenario(ctx)).RunAsync([new Phase(50, TimeSpan.FromSeconds(2), "prime")], "prime", cts.Token);
    }
    var fanoutMetrics = await FanoutMetricsUrlAsync();
    var rowsBefore = fanoutMetrics is null ? 0 : await SafeScrape(http, fanoutMetrics, "ig_fanout_feed_rows_total");
    await using var stats = new DockerStatsSampler(TimeSpan.FromSeconds(a.Int("stats-every", 5)));
    var runner = new OpenModelRunner(scenario, a.Int("max-inflight", 20_000), Math.Max(1, phases.Sum(p => p.Duration.TotalSeconds) / 300));
    Log($"run {label}: {scenarioName} {string.Join(" + ", phases.Select(p => $"{p.Rate}/s x {p.Duration.TotalSeconds}s ({p.Label})"))}");
    var cpu0 = Process.GetCurrentProcess().TotalProcessorTime; var wall = Stopwatch.StartNew();
    var result = await runner.RunAsync(phases, label, cts.Token);
    // The generator shares the host with the system under test: record what it consumed.
    result.Extra["generatorCpuCores"] = Math.Round((Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalSeconds / wall.Elapsed.TotalSeconds, 2);
    result.Extra["feedDiagnostics"] = ctx.Diagnostics.Snapshot();
    result.Extra["containerCpu"] = stats.Summary();
    result.Extra["feedConfig"] = await SnapshotConfigAsync(http);
    result.Extra["cold"] = cold;
    result.Extra["queues"] = await QueuesAsync() ?? "n/a";
    if (fanoutMetrics is not null) result.Extra["fanoutRowsWrittenDuringRun"] = await SafeScrape(http, fanoutMetrics, "ig_fanout_feed_rows_total") - rowsBefore;
    Log($"  -> offered {result.Offered}, ok {result.Ok} ({result.OkRps}/s), errors {result.Errors} ({result.ErrorRate:P2}), " +
        $"p50 {result.Latency.P50}ms p95 {result.Latency.P95}ms p99 {result.Latency.P99}ms p99.9 {result.Latency.P999}ms max {result.Latency.Max}ms; codes {JsonSerializer.Serialize(result.StatusCodes)}");
    return result;
}

// Space-separated metrics URLs of all fan-out worker replicas (sums are taken across replicas).
async Task<string?> FanoutMetricsUrlAsync() =>
    (await Sys.ServiceIpsAsync("fanout-worker")) is { Count: > 0 } ips ? string.Join(' ', ips.Select(ip => $"http://{ip}:8080/metrics")) : null;

async Task<double> SafeScrape(HttpClient http, string urls, string metric)
{
    try { double s = 0; foreach (var u in urls.Split(' ')) s += await PromScrape.SumAsync(http, u, metric); return s; }
    catch { return double.NaN; }
}

async Task<object?> QueuesAsync()
{
    try
    {
        var env = File.ReadLines(envFile).Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        using var h = new HttpClient();
        h.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{env["RABBITMQ_USER"]}:{env["RABBITMQ_PASSWORD"]}")));
        var arr = JsonNode.Parse(await h.GetStringAsync("http://127.0.0.1:15672/api/queues?columns=name,messages"))!.AsArray();
        return arr.Where(q => q!["messages"]?.GetValue<long>() > 0).ToDictionary(q => q!["name"]!.GetValue<string>(), q => q!["messages"]!.GetValue<long>());
    }
    catch (Exception e) { return "unavailable: " + e.Message; }
}

List<Phase> PhasesFromArgs()
{
    var rate = a.Double("rate", 100);
    var dur = TimeSpan.FromSeconds(a.Int("duration", 60));
    if (a.Has("spike"))
    {
        // --spike peak,atSeconds,forSeconds   (base = --rate)
        var s = a.Get("spike", "").Split(',').Select(double.Parse).ToArray();
        var at = TimeSpan.FromSeconds(s[1]); var len = TimeSpan.FromSeconds(s[2]);
        return [new(rate, at, "base"), new(s[0], len, "spike"), new(rate, dur - at - len, "recovery")];
    }
    return [new(rate, dur, a.Get("phase-label", "steady"))];
}

async Task RunCmdAsync()
{
    var m = SeedManifest.Load(a.Get("manifest", Path.Combine(repo, "benchmarks", "Results", "seed-manifest.json")));
    using var http = ApiClient.CreateHttp(a.Get("target", gateway), a.Int("connections", 2048), TimeSpan.FromSeconds(a.Int("timeout", 10)));
    var scenario = a.Get("scenario", "feed");
    var label = a.Get("label", $"{scenario}-{a.Get("rate", "100")}rps");
    var r = await OneRunAsync(scenario, PhasesFromArgs(), label, m, http, warm: !a.Bool("no-warmup", false), cold: a.Bool("cold", false));
    await SaveAsync(label, new { command = string.Join(' ', args), target = a.Get("target", gateway), seed = SeedSummary(m), result = r });
}

async Task RampAsync()
{
    var m = SeedManifest.Load(a.Get("manifest", Path.Combine(repo, "benchmarks", "Results", "seed-manifest.json")));
    using var http = ApiClient.CreateHttp(a.Get("target", gateway), a.Int("connections", 2048), TimeSpan.FromSeconds(a.Int("timeout", 10)));
    var rates = a.Get("rates", "100,1000,5000,10000").Split(',').Select(double.Parse).ToList();
    var step = TimeSpan.FromSeconds(a.Int("step", 30));
    var slo = a.Double("slo-p99", 1000);
    var maxErr = a.Double("max-error-rate", 0.01);
    var scenario = a.Get("scenario", "feed");
    var label = a.Get("label", $"ramp-{scenario}");
    var results = new List<object>();
    double? sustainable = null;
    var first = true;
    foreach (var rate in rates)
    {
        var r = await OneRunAsync(scenario, [new Phase(rate, step, $"{rate}/s")], $"{label}-{rate}", m, http, warm: first, cold: false);
        first = false;
        var meets = r.ErrorRate <= maxErr && r.Latency.P99 <= slo && r.OkRps >= 0.95 * rate;
        results.Add(new { rate, meetsSlo = meets, r.OkRps, r.ErrorRate, p50 = r.Latency.P50, p95 = r.Latency.P95, p99 = r.Latency.P99, p999 = r.Latency.P999, r.DroppedByGenerator, result = r });
        if (meets) sustainable = r.OkRps;
        Log($"  step {rate}/s: {(meets ? "MEETS" : "VIOLATES")} SLO (p99 <= {slo} ms, errors <= {maxErr:P0}, >= 95% of target)");
        if (!meets && a.Bool("stop-on-violation", true)) { Log("  stopping ramp: SLO violated"); break; }
        Log($"  cooldown {a.Int("cooldown", 10)}s");
        await Task.Delay(TimeSpan.FromSeconds(a.Int("cooldown", 10)));
    }
    Log($"maximum sustainable throughput (within SLO): {(sustainable is null ? "none of the steps met the SLO" : $"{sustainable:F0} req/s")}");
    await SaveAsync(label, new { command = string.Join(' ', args), target = a.Get("target", gateway), slo = new { p99Ms = slo, maxErrorRate = maxErr }, seed = SeedSummary(m), maxSustainableRps = sustainable, steps = results });
}

async Task FanoutAsync()
{
    var m = SeedManifest.Load(a.Get("manifest", Path.Combine(repo, "benchmarks", "Results", "seed-manifest.json")));
    using var http = ApiClient.CreateHttp(gateway, 512, TimeSpan.FromSeconds(30));
    using var plain = new HttpClient();
    var minter = TokenMinter.FromDotEnv(envFile);
    var admin = new ApiClient(http, minter.Mint(Guid.NewGuid(), "loadgen-admin", admin: true));
    var metricsUrl = await FanoutMetricsUrlAsync() ?? throw new InvalidOperationException("fanout-worker metrics not reachable");
    var image = File.ReadAllBytes(a.Get("upload-file", Path.Combine(repo, "benchmarks", "Scenarios", "sample.jpg")));
    var strategies = a.Get("strategies", "Push,Pull,Hybrid").Split(',');
    var authors = new List<(string Kind, SeedUser U)>();
    foreach (var c in m.Celebrities.Take(a.Int("celebrity-count", 1))) authors.Add(("celebrity", m.Users.First(u => u.Id == c)));
    foreach (var r in m.SampleRegularAuthors.Take(a.Int("regular-count", 1))) authors.Add(("regular", m.Users.First(u => u.Id == r)));
    var rows = new List<object>();
    foreach (var strategy in strategies)
    {
        await admin.SetFeedConfigAsync(strategy: strategy);
        await Task.Delay(3000);   // runtime config is cached for 2 s per instance
        foreach (var (kind, author) in authors)
        {
            var api = new ApiClient(http, minter.Mint(author.Id, author.Username));
            var mediaId = await api.UploadAsync(image, "fanout.jpg", "image/jpeg");
            await api.WaitMediaAsync(mediaId, TimeSpan.FromMinutes(2));
            var before = await SafeScrape(plain, metricsUrl, "ig_fanout_feed_rows_total");
            var created = Stopwatch.StartNew();
            var postId = await api.CreatePostAsync([mediaId], $"fanout experiment {strategy} {kind}");
            var createMs = created.Elapsed.TotalMilliseconds;
            // Visibility (polled concurrently with the fan-out watch, starting right after the post is created):
            // sample physical followers and poll their first feed page every 250 ms until the post shows up.
            var sample = m.FollowerSamples.TryGetValue(author.Id, out var s) ? s.Take(a.Int("followers-sample", 30)).ToList() : [];
            var visibleAfter = new List<double>(); var readMs = new List<double>();
            var visibility = Parallel.ForEachAsync(sample, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (f, ct) =>
            {
                var u = m.Users.FirstOrDefault(x => x.Id == f);
                if (u is null) return;
                var fa = new ApiClient(http, minter.Mint(u.Id, u.Username));
                for (var i = 0; i < 240; i++)
                {
                    var t = Stopwatch.StartNew();
                    var feed = await fa.FeedAsync(limit: 50, ct: ct);
                    lock (readMs) readMs.Add(t.Elapsed.TotalMilliseconds);
                    if (ApiClient.PostIds(feed).Contains(postId)) { lock (visibleAfter) visibleAfter.Add(created.Elapsed.TotalSeconds); return; }
                    await Task.Delay(250, ct);
                }
            });

            // Watch the fan-out counter until it is stable for 5 s (or 180 s timeout).
            double last = before, lastChangeAt = 0;
            while (created.Elapsed.TotalSeconds < 180)
            {
                await Task.Delay(500);
                var now = await SafeScrape(plain, metricsUrl, "ig_fanout_feed_rows_total");
                if (now != last) { last = now; lastChangeAt = created.Elapsed.TotalSeconds; }
                else if (created.Elapsed.TotalSeconds - lastChangeAt > 5 && created.Elapsed.TotalSeconds > 6) break;
            }
            await visibility;
            readMs.Sort(); visibleAfter.Sort();
            var row = new
            {
                strategy, author = kind, logicalFollowers = author.Followers, postId, createPostMs = Math.Round(createMs, 1),
                feedRowsWritten = last - before, fanoutSettledSeconds = Math.Round(lastChangeAt, 1),
                followersSampled = sample.Count, followersSeeingPost = visibleAfter.Count,
                visibilityP50Seconds = visibleAfter.Count == 0 ? (double?)null : Math.Round(visibleAfter[visibleAfter.Count / 2], 1),
                visibilityMaxSeconds = visibleAfter.Count == 0 ? (double?)null : Math.Round(visibleAfter[^1], 1),
                followerFeedReadP50Ms = readMs.Count == 0 ? 0 : Math.Round(readMs[readMs.Count / 2], 1),
                followerFeedReadMaxMs = readMs.Count == 0 ? 0 : Math.Round(readMs[^1], 1)
            };
            Log(JsonSerializer.Serialize(row));
            rows.Add(row);
        }
    }
    await admin.SetFeedConfigAsync(strategy: a.Get("restore-strategy", "Hybrid"));
    await SaveAsync(a.Get("label", "fanout-comparison"), new { command = string.Join(' ', args), seed = SeedSummary(m), rows });
}

async Task ConfigAsync()
{
    using var http = ApiClient.CreateHttp(gateway);
    var admin = new ApiClient(http, TokenMinter.FromDotEnv(envFile).Mint(Guid.NewGuid(), "loadgen-admin", admin: true));
    await admin.SetFeedConfigAsync(a.Has("strategy") ? a.Get("strategy", "") : null, a.Has("visibility") ? a.Get("visibility", "") : null,
        a.Has("ranking") ? a.Bool("ranking", true) : null);
    Console.WriteLine((await admin.GetJsonAsync("api/feed/admin/config"))?.ToJsonString());
}

object SeedSummary(SeedManifest m) => new
{
    m.RunId, users = m.Users.Count, m.PhysicalEdges, m.PhantomEdges, logicalUsers = m.Users.Count + m.PhantomEdges, m.Posts, m.PushRows,
    celebrities = m.Users.Where(u => u.Celebrity).Select(u => new { u.Id, u.Followers }), m.Options
};

async Task SaveAsync(string label, object payload)
{
    Directory.CreateDirectory(outDir);
    var doc = new { label, environment = await Sys.EnvironmentAsync(), payload };
    var path = Path.Combine(outDir, $"{DateTime.UtcNow:HHmmss}-{label}.json");
    await File.WriteAllTextAsync(path, JsonSerializer.Serialize(doc, LgJson.Options));
    Log($"saved {path}");
}

static string FindRepoRoot()
{
    var d = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (d is not null && !File.Exists(Path.Combine(d.FullName, "Instagram.slnx"))) d = d.Parent;
    return d?.FullName ?? Directory.GetCurrentDirectory();
}

sealed class Args
{
    private readonly Dictionary<string, string> _v = new(StringComparer.OrdinalIgnoreCase);
    public static Args Parse(string[] args)
    {
        var r = new Args();
        for (var i = 1; i < args.Length; i++)
            if (args[i].StartsWith("--"))
                r._v[args[i][2..]] = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "true";
        return r;
    }
    public bool Has(string k) => _v.ContainsKey(k);
    public string Get(string k, string d) => _v.TryGetValue(k, out var v) ? v : d;
    public int Int(string k, int d) => _v.TryGetValue(k, out var v) ? int.Parse(v) : d;
    public double Double(string k, double d) => _v.TryGetValue(k, out var v) ? double.Parse(v, System.Globalization.CultureInfo.InvariantCulture) : d;
    public bool Bool(string k, bool d) => _v.TryGetValue(k, out var v) ? bool.Parse(v) : d;
}

sealed class LgHostEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "LoadTest";
    public string ApplicationName { get; set; } = "load-generator";
    public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
}

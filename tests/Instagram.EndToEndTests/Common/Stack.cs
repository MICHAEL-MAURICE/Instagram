using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Instagram.LoadGenerator;

namespace Instagram.EndToEndTests;

/// <summary>
/// Connection to a LIVE compose stack. Nothing here is mocked: requests go through the YARP gateway
/// to the real services, Cassandra, Redis, RabbitMQ, RustFS and the nginx CDN. Faults are injected with
/// the docker CLI against the real containers. If the stack is not reachable every test is SKIPPED.
/// </summary>
public sealed class Stack : IAsyncLifetime
{
    public string Gateway { get; } = Environment.GetEnvironmentVariable("IG_E2E_GATEWAY") ?? "http://localhost:8080";
    public string Cdn { get; private set; } = "http://localhost:8088";
    public string Repo { get; } = FindRepo();
    public HttpClient Http { get; private set; } = null!;
    public HttpClient Plain { get; } = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    public TokenMinter Minter { get; private set; } = null!;
    public ApiClient Admin { get; private set; } = null!;
    public Dictionary<string, string> Env { get; } = [];
    public bool Available { get; private set; }
    public string? UnavailableReason { get; private set; }
    public string RunId { get; } = DateTime.UtcNow.ToString("HHmmss");
    private readonly Dictionary<string, TestUser> _users = [];
    private readonly SemaphoreSlim _userLock = new(1, 1);

    public async Task InitializeAsync()
    {
        Http = ApiClient.CreateHttp(Gateway, 256, TimeSpan.FromSeconds(60));
        try
        {
            using var r = await Http.GetAsync("health/ready");
            Available = r.IsSuccessStatusCode;
            if (!Available) UnavailableReason = $"gateway health returned {(int)r.StatusCode}";
        }
        catch (Exception e) { UnavailableReason = $"gateway {Gateway} unreachable: {e.Message}"; }
        var envPath = Path.Combine(Repo, ".env");
        if (File.Exists(envPath))
            foreach (var l in File.ReadLines(envPath))
                if (!l.StartsWith('#') && l.Split('=', 2) is [var k, var v]) Env[k] = v;
        if (Available && !Env.ContainsKey("JWT_SIGNING_KEY")) { Available = false; UnavailableReason = ".env with the local dev signing key not found"; }
        if (!Available) return;
        Cdn = Env.GetValueOrDefault("CDN_PUBLIC_URL", Cdn);
        Minter = TokenMinter.FromDotEnv(envPath);
        Admin = new ApiClient(Http, Minter.Mint(Guid.NewGuid(), "e2e-admin", admin: true));
    }

    public Task DisposeAsync() { Http?.Dispose(); Plain.Dispose(); return Task.CompletedTask; }

    public void RequireStack() => Skip.IfNot(Available, $"Live stack not available ({UnavailableReason}). Start it with `docker compose up -d`.");

    /// <summary>A real account created through identity-api (Postgres) whose profile is projected into Cassandra by social-api.
    /// Cached per run so the per-IP auth rate limit (30/min) is respected.</summary>
    public async Task<TestUser> UserAsync(string name)
    {
        await _userLock.WaitAsync();
        try
        {
            if (_users.TryGetValue(name, out var existing)) return existing;
            var username = $"e2e{RunId}{name}".ToLowerInvariant();
            var resp = await ApiClient.RetryAsync(() => Http.PostAsJsonAsync("api/auth/register",
                new { username, email = $"{username}@example.invalid", password = "E2e-Passw0rd!x", displayName = name }), default);
            var j = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            var user = new TestUser(name, username, j["userId"]!.GetValue<Guid>(), new ApiClient(Http, j["accessToken"]!.GetValue<string>()));
            // The social profile is created asynchronously from UserRegistered (Postgres outbox -> RabbitMQ -> social-api).
            await Eventually(async () => { using var r = await user.Api.SendAsync(HttpMethod.Get, "api/users/me"); return r.IsSuccessStatusCode; },
                TimeSpan.FromSeconds(60), $"profile projection for {username}");
            _users[name] = user;
            return user;
        }
        finally { _userLock.Release(); }
    }

    public async Task FollowAsync(TestUser follower, TestUser target)
    {
        using var r = await follower.Api.SendAsync(HttpMethod.Post, $"api/users/{target.Id}/follow");
        Assert.True(r.IsSuccessStatusCode, $"follow -> {(int)r.StatusCode}");
    }

    public async Task<Guid> PublishImageAsync(TestUser author, string caption, byte[]? image = null)
    {
        var media = await author.Api.UploadAsync(image ?? SampleImage(), "e2e.jpg", "image/jpeg");
        var m = await author.Api.WaitMediaAsync(media, TimeSpan.FromMinutes(3));
        Assert.Equal("Ready", m["status"]!.GetValue<string>());
        return await author.Api.CreatePostAsync([media], caption);
    }

    public byte[] SampleImage() => File.ReadAllBytes(Path.Combine(Repo, "benchmarks", "Scenarios", "sample.jpg"));

    public async Task<bool> FeedContainsAsync(TestUser viewer, Guid postId, int limit = 50) =>
        ApiClient.PostIds(await viewer.Api.FeedAsync(limit: limit)).Contains(postId);

    // ------------------------------------------------------------------ docker fault injection

    /// <summary>Runs a docker CLI command and FAILS the test if it exits non-zero (a fault that was not injected must never look like resilience).</summary>
    public static async Task<string> Docker(string args, int timeoutMs = 180_000)
    {
        var output = await Sys.RunAsync("docker", args, timeoutMs);
        if (output.Contains("\n[exit ") || output.StartsWith("[exit ")) throw new InvalidOperationException($"docker {args} failed: {output}");
        return output;
    }

    public static async Task WaitHealthyAsync(string container, TimeSpan timeout)
    {
        await Eventually(async () => (await Docker($"inspect -f {{{{.State.Health.Status}}}} {container}")).Trim() == "healthy", timeout, $"{container} healthy");
    }

    public async Task<double> MetricAsync(string service, string metric, string? label = null)
    {
        double sum = 0;
        foreach (var ip in await Sys.ServiceIpsAsync(service)) sum += await PromScrape.SumAsync(Plain, $"http://{ip}:8080/metrics", metric, label);
        return sum;
    }

    public static async Task Eventually(Func<Task<bool>> condition, TimeSpan timeout, string what, int pollMs = 500)
    {
        var sw = Stopwatch.StartNew();
        Exception? last = null;
        while (sw.Elapsed < timeout)
        {
            try { if (await condition()) return; } catch (Exception e) { last = e; }
            await Task.Delay(pollMs);
        }
        throw new TimeoutException($"timed out after {timeout.TotalSeconds:F0}s waiting for {what}" + (last is null ? "" : $" (last error: {last.Message})"));
    }

    public static async Task<double> TimeUntil(Func<Task<bool>> condition, TimeSpan timeout, string what)
    {
        var sw = Stopwatch.StartNew();
        await Eventually(condition, timeout, what, 250);
        return Math.Round(sw.Elapsed.TotalSeconds, 2);
    }

    private static string FindRepo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Instagram.slnx"))) d = d.Parent;
        return d?.FullName ?? Directory.GetCurrentDirectory();
    }
}

public sealed record TestUser(string Name, string Username, Guid Id, ApiClient Api);

[CollectionDefinition("stack")]
public sealed class StackCollection : ICollectionFixture<Stack>;

/// <summary>
/// Records the ACTUAL outcome and measurements of a mandatory scenario to artifacts/scenarios/&lt;id&gt;.json
/// (Passed / Failed with the error). docs/testing/TEST-RESULTS.md is generated from these files.
/// </summary>
public sealed class Scenario(string id, string title, Stack stack)
{
    public Dictionary<string, object?> Measurements { get; } = [];
    public List<string> Notes { get; } = [];
    public void Measure(string key, object? value) => Measurements[key] = value;
    public void Note(string n) => Notes.Add(n);

    public static async Task RunAsync(Stack stack, string id, string title, Func<Scenario, Task> body)
    {
        stack.RequireStack();
        var s = new Scenario(id, title, stack);
        var sw = Stopwatch.StartNew();
        try
        {
            await body(s);
            s.Write("Passed", sw.Elapsed, null);
        }
        catch (SkipException skip)
        {
            s.Write("NotExecuted", sw.Elapsed, skip.Message);   // prerequisites missing: recorded explicitly, never as passed
            throw;
        }
        catch (Exception e)
        {
            s.Write("Failed", sw.Elapsed, e.GetType().Name + ": " + e.Message);
            throw;
        }
    }

    private void Write(string status, TimeSpan elapsed, string? error)
    {
        var dir = Path.Combine(stack.Repo, "artifacts", "scenarios");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"{id}.json"), JsonSerializer.Serialize(new
        {
            id, title, status, error, executedAtUtc = DateTimeOffset.UtcNow, durationSeconds = Math.Round(elapsed.TotalSeconds, 1),
            measurements = Measurements, notes = Notes
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}

public static class HttpAssert
{
    public static async Task<HttpStatusCode> StatusAsync(Task<HttpResponseMessage> call)
    {
        using var r = await call;
        return r.StatusCode;
    }
}

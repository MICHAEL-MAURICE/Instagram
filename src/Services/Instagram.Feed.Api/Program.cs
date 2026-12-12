using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Security;
using Instagram.BuildingBlocks.Storage;
using Instagram.Feed.Api;
using Instagram.Feed.Core;
using Instagram.Ranking.Protos;
using Instagram.Social.Data;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("feed-api");
builder.Services.AddSocialData(builder.Configuration);
builder.Services.AddCelebrityDirectory();
builder.Services.AddTieredCaching(builder.Configuration);
builder.Services.AddObjectStorage(builder.Configuration);
builder.Services.AddScoped<FeedService>();
builder.Services.AddSingleton<RankingClient>();
builder.Services.AddHostedService<RankingWarmup>();
builder.Services.AddGrpcClient<Ranker.RankerClient>(o => o.Address = new Uri(builder.Configuration["Ranking:Address"] ?? "http://localhost:8081"))
    .ConfigureChannel(c => c.MaxRetryAttempts = 0);

// Load shedding: bounded in-flight feed requests per instance; beyond that fail fast with 503 so
// queues do not build up and latency for admitted requests stays bounded.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status503ServiceUnavailable;
    o.OnRejected = (ctx, _) => { ctx.HttpContext.Response.Headers.RetryAfter = "1"; return ValueTask.CompletedTask; };
    // 128 permits + 64 queued: chosen by the limiter experiment (docs/performance/PERFORMANCE.md, optimization 2). A deeper
    // queue (512+256) only added latency to admitted requests under overload without raising goodput.
    o.AddConcurrencyLimiter("feed", l => { l.PermitLimit = builder.Configuration.GetValue("Feed:MaxConcurrentRequests", 128); l.QueueLimit = builder.Configuration.GetValue("Feed:MaxQueuedRequests", 64); });
});

var app = builder.Build();
app.MapServiceDefaults();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/api/feed", async (string? cursor, int? limit, HttpContext http, FeedService feed, CancellationToken ct) =>
{
    try { return Results.Ok(await feed.GetAsync(http.User.GetUserId(), cursor, limit, ct)); }
    catch (BadHttpRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (Cassandra.NoHostAvailableException)
    {
        // Fail closed: without the source of truth we cannot guarantee visibility rules.
        return Results.Problem("feed temporarily unavailable", statusCode: 503);
    }
}).RequireAuthorization().RequireRateLimiting("feed");

var admin = app.MapGroup("/api/feed/admin").RequireAuthorization("admin");
admin.MapGet("/config", async (FeedRuntimeConfig cfg, CelebrityDirectory celebs, RankingClient ranking, RedisCircuit redis) =>
{
    var (s, v, r) = await cfg.GetAsync();
    return Results.Ok(new { strategy = s.ToString(), visibility = v.ToString(), rankingEnabled = r, rankingCircuitOpen = ranking.CircuitOpen,
        redisCircuit = redis.State, celebrityCount = celebs.Count, celebrityDirectoryRefreshed = celebs.LastRefresh });
});
admin.MapPut("/config", async (FeedConfigRequest req, FeedRuntimeConfig cfg) =>
    await cfg.SetAsync(req.Strategy, req.Visibility, req.RankingEnabled) ? Results.NoContent() : Results.Problem("redis unavailable; runtime config not changed", statusCode: 503));
admin.MapGet("/celebrities", (CelebrityDirectory celebs) => Results.Ok(celebs.Snapshot.Select(kv => new { userId = kv.Key, state = kv.Value.ToString() })));

app.Run();

public sealed record FeedConfigRequest(FeedStrategy? Strategy, VisibilityMode? Visibility, bool? RankingEnabled);
public partial class Program;

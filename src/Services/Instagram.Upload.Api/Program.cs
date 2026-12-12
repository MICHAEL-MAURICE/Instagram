using System.Threading.RateLimiting;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Outbox;
using Instagram.BuildingBlocks.Security;
using Instagram.BuildingBlocks.Storage;
using Instagram.Upload.Api;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("upload-api");
builder.Services.Configure<UploadOptions>(builder.Configuration.GetSection("Upload"));
// Chunk bodies are bounded by the max chunk size (+ slack); the whole file never passes through one request.
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = builder.Configuration.GetValue("Upload:MaxChunkSize", 16 * 1024 * 1024) + 64 * 1024);

builder.Services.AddDbContext<UploadDb>(o => o.UseNpgsql(builder.Configuration.GetConnectionString("Uploads"),
    // No retrying execution strategy: writes use explicit transactions (entity + outbox row), which a
    // retrying strategy cannot replay safely. Transient failures surface to the caller, who retries idempotently.
    npg => npg.MigrationsHistoryTable("__ef_migrations", "uploads")));
builder.Services.AddObjectStorage(builder.Configuration);
builder.Services.AddRabbitMqMessaging(builder.Configuration);
builder.Services.AddScoped<UploadService>();
builder.Services.AddHostedService<OutboxRelay<UploadDb>>();
builder.Services.AddSingleton<UploadSweeper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UploadSweeper>());
builder.Services.AddHealthChecks().AddDbContextCheck<UploadDb>("postgres", tags: ["ready"]);

// Per-user concurrency limit on chunk PUTs: protects the service from a single client opening
// hundreds of parallel streams; clients adapt their concurrency on 429 (AIMD).
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = (ctx, _) => { ctx.HttpContext.Response.Headers.RetryAfter = "1"; return ValueTask.CompletedTask; };
    o.AddPolicy("chunks", ctx => RateLimitPartition.GetConcurrencyLimiter(
        ctx.User.TryGetUserId()?.ToString() ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anon",
        _ => new ConcurrencyLimiterOptions { PermitLimit = builder.Configuration.GetValue("Upload:MaxParallelChunksPerUser", 8), QueueLimit = 4 }));
});

var app = builder.Build();
app.MapServiceDefaults();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<UploadDb>();
    var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
    var so = scope.ServiceProvider.GetRequiredService<IOptions<StorageOptions>>().Value;
    await RetryStartup.RunAsync(() => db.Database.MigrateAsync(), app.Logger, "upload migrations");
    await RetryStartup.RunAsync(async () =>
    {
        await storage.EnsureBucketAsync(so.TempBucket, so.TempObjectExpiryDays);
        await storage.EnsureBucketAsync(so.QuarantineBucket);
    }, app.Logger, "upload buckets");
}

var g = app.MapGroup("/api/uploads").RequireAuthorization();

g.MapPost("/initiate", async (InitiateRequest req, HttpContext http, UploadService svc, CancellationToken ct) =>
    ToResult(await svc.InitiateAsync(http.User.GetUserId(), req, ct)));

g.MapPut("/{sessionId:guid}/chunks/{chunkNumber:int}", async (Guid sessionId, int chunkNumber, HttpContext http, UploadService svc,
        [FromHeader(Name = "X-Chunk-Sha256")] string? sha, CancellationToken ct) =>
    ToResult(await svc.PutChunkAsync(http.User.GetUserId(), sessionId, chunkNumber, sha, http.Request.ContentLength, http.Request.Body, ct)))
    .RequireRateLimiting("chunks");

g.MapGet("/{sessionId:guid}/status", async (Guid sessionId, HttpContext http, UploadService svc, CancellationToken ct) =>
    ToResult(await svc.StatusAsync(http.User.GetUserId(), sessionId, ct)));

g.MapPost("/{sessionId:guid}/complete", async (Guid sessionId, HttpContext http, UploadService svc, CancellationToken ct) =>
    ToResult(await svc.CompleteAsync(http.User.GetUserId(), sessionId, ct)));

g.MapDelete("/{sessionId:guid}", async (Guid sessionId, HttpContext http, UploadService svc, CancellationToken ct) =>
    ToResult(await svc.CancelAsync(http.User.GetUserId(), sessionId, ct)));

app.Run();

static IResult ToResult<T>(Outcome<T> o) => o.Error is null
    ? Results.Json(o.Value, statusCode: o.StatusCode)
    : Results.Problem(title: o.Error, statusCode: o.StatusCode, extensions: o.Details is null ? null : new Dictionary<string, object?> { ["details"] = o.Details });

public partial class Program;

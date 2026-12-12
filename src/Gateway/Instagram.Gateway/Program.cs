using System.Threading.RateLimiting;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Security;
using Microsoft.AspNetCore.RateLimiting;
using Yarp.ReverseProxy.Transforms;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("gateway");
var cfg = builder.Configuration;
var limits = cfg.GetSection("Gateway").Get<GatewayOptions>() ?? new GatewayOptions();

builder.Services.AddAuthorizationBuilder().AddPolicy("authenticated", p => p.RequireAuthenticatedUser());

builder.Services.AddReverseProxy()
    .LoadFromConfig(cfg.GetSection("ReverseProxy"))
    .AddTransforms(t =>
    {
        // Never trust identity headers coming from the internet; services read the validated JWT themselves.
        t.AddRequestHeaderRemove("X-User-Id");
        t.AddRequestTransform(ctx =>
        {
            ctx.ProxyRequest.Headers.Remove("X-Correlation-Id");
            ctx.ProxyRequest.Headers.TryAddWithoutValidation("X-Correlation-Id", CorrelationContext.Current ?? ctx.HttpContext.TraceIdentifier);
            return ValueTask.CompletedTask;
        });
    });

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = (ctx, _) =>
    {
        if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
            ctx.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retry.TotalSeconds)).ToString();
        Telemetry.RateLimited.Add(1, new KeyValuePair<string, object?>("policy", ctx.HttpContext.GetEndpoint()?.DisplayName));
        return ValueTask.CompletedTask;
    };
    // Global load shedding: bounded in-flight requests at the edge protect every service behind it.
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
        RateLimitPartition.GetConcurrencyLimiter("global", _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = limits.MaxConcurrentRequests,
            QueueLimit = limits.MaxQueuedRequests,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        }));
    // Per-principal token buckets: authenticated users by sub, anonymous callers by client IP.
    o.AddPolicy("api", ctx => TokenBucket(ctx, limits.ApiRequestsPerSecond, limits.ApiBurst));
    o.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter("auth:" + ClientIp(ctx), _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = limits.AuthRequestsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
    }));
    o.AddPolicy("upload", ctx => TokenBucket(ctx, limits.UploadChunksPerSecond, limits.UploadBurst));
});

static RateLimitPartition<string> TokenBucket(HttpContext ctx, int perSecond, int burst)
{
    var key = ctx.User.TryGetUserId()?.ToString("N") ?? "ip:" + ClientIp(ctx);
    return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
    {
        TokenLimit = burst, TokensPerPeriod = perSecond, ReplenishmentPeriod = TimeSpan.FromSeconds(1),
        QueueLimit = 0, AutoReplenishment = true
    });
}

static string ClientIp(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(limits.AllowedOrigins)
    .AllowAnyHeader().AllowAnyMethod().AllowCredentials()
    .WithExposedHeaders("X-Correlation-Id", "Retry-After", "Location")));

var app = builder.Build();
app.MapServiceDefaults();
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h.XContentTypeOptions = "nosniff";
    h.XFrameOptions = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    await next();
});
app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.UseWebSockets();
app.MapReverseProxy(p => p.Use(async (ctx, next) =>
{
    // Per-route body limits: uploads get chunk-sized bodies, everything else 1 MB (set via MaxRequestBodyBytes).
    var routeId = ctx.GetReverseProxyFeature().Route.Config.RouteId;
    var feature = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (feature is { IsReadOnly: false })
        feature.MaxRequestBodySize = routeId == "uploads" ? limits.MaxUploadBodyBytes : limits.MaxApiBodyBytes;
    await next();
}));
app.Run();

public sealed class GatewayOptions
{
    public int MaxConcurrentRequests { get; set; } = 4096;
    public int MaxQueuedRequests { get; set; } = 1024;
    public int ApiRequestsPerSecond { get; set; } = 50;
    public int ApiBurst { get; set; } = 100;
    public int AuthRequestsPerMinute { get; set; } = 30;
    public int UploadChunksPerSecond { get; set; } = 40;
    public int UploadBurst { get; set; } = 80;
    public long MaxUploadBodyBytes { get; set; } = 8 * 1024 * 1024 + 64 * 1024;
    public long MaxApiBodyBytes { get; set; } = 1024 * 1024;
    public string[] AllowedOrigins { get; set; } = ["http://localhost:8080", "http://localhost:5173"];
}

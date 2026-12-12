using Amazon.CloudFront;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Storage;
using Instagram.Contracts;
using Instagram.Maintenance.Worker;
using Instagram.Social.Data;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("maintenance-worker");
var cfg = builder.Configuration;
builder.Services.AddSocialData(cfg);
builder.Services.AddTieredCaching(cfg);
builder.Services.AddObjectStorage(cfg);
builder.Services.AddRabbitMqMessaging(cfg);
builder.Services.Configure<RewarmOptions>(cfg.GetSection("Rewarm"));
builder.Services.Configure<ReconciliationOptions>(cfg.GetSection("Reconciliation"));
builder.Services.Configure<OpsOptions>(cfg.GetSection("Ops"));
builder.Services.AddSingleton<ReplicaStorage>();
builder.Services.AddSingleton<OpsService>();
builder.Services.AddSingleton<DlqReplayer>();
builder.Services.AddSingleton<ReconciliationJobs>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReconciliationJobs>());
builder.Services.AddHttpClient("cdn", c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient("rabbit-mgmt", c => c.Timeout = TimeSpan.FromSeconds(5));
builder.Services.AddHttpClient("prometheus", c => c.Timeout = TimeSpan.FromSeconds(3));
builder.Services.AddSingleton<ICdnInvalidator>(sp =>
{
    var distribution = cfg["Cdn:CloudFrontDistributionId"];
    if (!string.IsNullOrWhiteSpace(distribution)) return new CloudFrontInvalidator(new AmazonCloudFrontClient(), distribution);
    return new NginxCacheInvalidator(cfg["Cdn:NginxCacheDirectory"] ?? "/var/cache/nginx/media", sp.GetRequiredService<ILogger<NginxCacheInvalidator>>());
});

builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.MaintenanceDeletion,
    RoutingKeys = [MessagingExtensions.RoutingKey<PostDeleted>(), MessagingExtensions.RoutingKey<MediaDeletionRequested>()],
    Concurrency = 4
}).Handle<PostDeleted, DeletionHandlers>().Handle<MediaDeletionRequested, DeletionHandlers>();

builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.MaintenanceReplication,
    RoutingKeys = [MessagingExtensions.RoutingKey<MediaProcessingCompleted>()],
    Concurrency = 4
}).Handle<MediaProcessingCompleted, ReplicationHandler>();

builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.Analytics,
    RoutingKeys = [MessagingExtensions.RoutingKey<PostLiked>(), MessagingExtensions.RoutingKey<CommentCreated>()],
    Concurrency = 16,
    UseInbox = false // approximate analytics; skip the per-message inbox round trip
}).Handle<PostLiked, EngagementAnalytics>().Handle<CommentCreated, EngagementAnalytics>();

builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.MaintenanceRewarm,
    RoutingKeys = [MessagingExtensions.RoutingKey<MediaRewarmRequested>()],
    Concurrency = 2
}).Handle<MediaRewarmRequested, RewarmHandler>();

var app = builder.Build();
app.MapServiceDefaults();
var replicaStorage = app.Services.GetRequiredService<ReplicaStorage>();
if (replicaStorage.Enabled)
{
    var so = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<StorageOptions>>().Value;
    await RetryStartup.RunAsync(() => replicaStorage.Storage!.EnsureBucketAsync(so.MediaBucket), app.Logger, "replica media bucket");
    if (so.AnonymousCdnOriginRead)
        await RetryStartup.RunAsync(() => replicaStorage.Storage!.AllowAnonymousReadAsync(so.MediaBucket), app.Logger, "replica CDN read policy");
}
app.UseAuthentication();
app.UseAuthorization();

var ops = app.MapGroup("/api/ops").RequireAuthorization("admin");
ops.MapGet("/summary", async (OpsService svc, CancellationToken ct) => Results.Ok(await svc.SummaryAsync(ct)));
ops.MapGet("/queues", async (OpsService svc, CancellationToken ct) => Results.Ok(await svc.QueuesAsync(ct)));
ops.MapPost("/dlq/{queue}/replay", async (string queue, int? max, DlqReplayer replayer, CancellationToken ct) =>
    Results.Ok(new { replayed = await replayer.ReplayAsync(queue, max ?? 1000, ct) }));
ops.MapPost("/reconcile", async (ReconciliationJobs jobs, CancellationToken ct) =>
{
    var counters = await jobs.RepairCountersAsync(ct);
    var (scanned, deleted) = await jobs.SweepOrphansAsync(ct);
    return Results.Ok(new { countersRepaired = counters, objectsScanned = scanned, orphansDeleted = deleted });
});
ops.MapGet("/deletions/{mediaId:guid}", async (Guid mediaId, DeletionJobRepository jobs) =>
    Results.Ok(new { status = await jobs.GetStatusAsync(mediaId), steps = await jobs.GetStepsAsync(mediaId) }));
ops.MapGet("/replication/{mediaId:guid}", async (Guid mediaId, MediaRepository media) => Results.Ok(await media.GetReplicationAsync(mediaId)));
app.Run();

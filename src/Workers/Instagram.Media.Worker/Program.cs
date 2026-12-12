using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Storage;
using Instagram.Contracts;
using Instagram.Media.Processing;
using Instagram.Media.Worker;
using Instagram.Social.Data;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("media-worker", authentication: false);
builder.Services.Configure<MediaWorkerOptions>(builder.Configuration.GetSection("Media"));
builder.Services.Configure<ImageOptions>(builder.Configuration.GetSection("Media:Image"));
builder.Services.Configure<VideoOptions>(builder.Configuration.GetSection("Media:Video"));
builder.Services.AddSingleton(sp => new ImagePipeline(sp.GetRequiredService<IOptions<ImageOptions>>().Value));
builder.Services.AddSingleton(sp => new VideoPipeline(sp.GetRequiredService<IOptions<VideoOptions>>().Value));
builder.Services.AddSingleton<IMalwareScanner>(sp =>
{
    var o = sp.GetRequiredService<IOptions<MediaWorkerOptions>>().Value;
    var log = sp.GetRequiredService<ILogger<Program>>();
    if (!string.IsNullOrWhiteSpace(o.ClamAvHost)) { log.LogInformation("Malware scanning: ClamAV at {Host}:{Port}", o.ClamAvHost, o.ClamAvPort); return new ClamAvScanner(o.ClamAvHost, o.ClamAvPort); }
    log.LogWarning("Malware scanning: DEMO signature scanner (EICAR + structural checks). NOT production protection - configure Media:ClamAvHost.");
    return new DemoSignatureScanner();
});
builder.Services.AddSingleton<IModerationProvider>(sp =>
{
    var o = sp.GetRequiredService<IOptions<MediaWorkerOptions>>().Value;
    sp.GetRequiredService<ILogger<Program>>().LogWarning("Moderation: DEMO keyword provider (filename rules only). NOT production moderation.");
    return new DemoKeywordModerationProvider(o.ModerationReviewKeywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), o.ModerationBlockKeywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
});

builder.Services.AddSocialData(builder.Configuration);
builder.Services.AddObjectStorage(builder.Configuration);
builder.Services.AddTieredCaching(builder.Configuration);
builder.Services.AddRabbitMqMessaging(builder.Configuration);
var concurrency = builder.Configuration.GetValue<ushort>("Media:Concurrency", 2);
builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.MediaProcessing,
    RoutingKeys = [MessagingExtensions.RoutingKey<MediaProcessingRequested>()],
    Concurrency = concurrency,
    Prefetch = concurrency // CPU-bound: do not hoard messages other workers could take
}).Handle<MediaProcessingRequested, MediaProcessingHandler>();

var app = builder.Build();
app.MapServiceDefaults();
await using (var scope = app.Services.CreateAsyncScope())
{
    var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
    var so = scope.ServiceProvider.GetRequiredService<IOptions<StorageOptions>>().Value;
    await RetryStartup.RunAsync(() => storage.EnsureBucketAsync(so.MediaBucket), app.Logger, "media bucket");
    if (so.AnonymousCdnOriginRead)
        await RetryStartup.RunAsync(() => storage.AllowAnonymousReadAsync(so.MediaBucket), app.Logger, "media bucket CDN read policy");
    Directory.CreateDirectory(app.Services.GetRequiredService<IOptions<MediaWorkerOptions>>().Value.WorkDirectory);
}
app.Run();

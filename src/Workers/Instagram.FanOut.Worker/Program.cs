using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Instagram.FanOut.Worker;
using Instagram.Social.Data;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("fanout-worker", authentication: false);
builder.Services.AddSocialData(builder.Configuration);
builder.Services.AddTieredCaching(builder.Configuration);
builder.Services.AddRabbitMqMessaging(builder.Configuration);
builder.Services.AddSingleton<FanOutTracker>();
builder.Services.AddScoped<FanOutCoordinator>();
builder.Services.AddScoped<CelebrityClassifierService>();
builder.Services.AddHostedService<CelebrityTransitionSweeper>();

var cfg = builder.Configuration;
builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.FanOutCoordinator,
    RoutingKeys = [MessagingExtensions.RoutingKey<PostPublished>()],
    Concurrency = cfg.GetValue<ushort>("FanOut:CoordinatorConcurrency", 4)
}).Handle<PostPublished, PostPublishedHandler>();

builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.FanOutBatches,
    RoutingKeys = [MessagingExtensions.RoutingKey<FanOutRequested>()],
    Concurrency = cfg.GetValue<ushort>("FanOut:BatchConcurrency", 8),
    UseInbox = true
}).Handle<FanOutRequested, FanOutBatchHandler>();

builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.FanOutGraph,
    RoutingKeys =
    [
        MessagingExtensions.RoutingKey<UserFollowed>(), MessagingExtensions.RoutingKey<UserUnfollowed>(), MessagingExtensions.RoutingKey<UserBlocked>(),
        MessagingExtensions.RoutingKey<PostDeleted>(), MessagingExtensions.RoutingKey<CelebrityStatusChanged>()
    ],
    Concurrency = 8
})
.Handle<UserFollowed, GraphEventsHandler>()
.Handle<UserUnfollowed, GraphEventsHandler>()
.Handle<UserBlocked, GraphEventsHandler>()
.Handle<PostDeleted, GraphEventsHandler>()
.Handle<CelebrityStatusChanged, GraphEventsHandler>();

var app = builder.Build();
app.MapServiceDefaults();
app.Run();

using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Security;
using Instagram.Contracts;
using Instagram.Notifications.Api;
using Instagram.Social.Data;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("notifications-api");
builder.Services.AddSocialData(builder.Configuration);
builder.Services.AddTieredCaching(builder.Configuration);
builder.Services.AddCassandraInbox(); // overrides Redis inbox: notifications must not be duplicated
builder.Services.AddRabbitMqMessaging(builder.Configuration);
builder.Services.AddSingleton<ConnectionTracker>();
builder.Services.AddHostedService<FeedSignalRelay>();
builder.Services.AddSignalR().AddStackExchangeRedis(builder.Configuration["Redis:Configuration"] ?? "localhost:6379", o => o.Configuration.ChannelPrefix = StackExchange.Redis.RedisChannel.Literal("signalr"));

builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.Notifications,
    RoutingKeys =
    [
        MessagingExtensions.RoutingKey<PostLiked>(), MessagingExtensions.RoutingKey<CommentCreated>(), MessagingExtensions.RoutingKey<UserFollowed>(),
        MessagingExtensions.RoutingKey<DirectMessageSent>(), MessagingExtensions.RoutingKey<MediaProcessingCompleted>(),
        MessagingExtensions.RoutingKey<MediaProcessingFailed>(), MessagingExtensions.RoutingKey<NotificationRequested>()
    ],
    Concurrency = 16
})
.Handle<PostLiked, NotificationHandlers>().Handle<CommentCreated, NotificationHandlers>().Handle<UserFollowed, NotificationHandlers>()
.Handle<DirectMessageSent, NotificationHandlers>().Handle<MediaProcessingCompleted, NotificationHandlers>()
.Handle<MediaProcessingFailed, NotificationHandlers>().Handle<NotificationRequested, NotificationHandlers>();

var app = builder.Build();
app.MapServiceDefaults();
app.UseAuthentication();
app.UseAuthorization();
app.MapHub<NotificationHub>("/hubs/notifications");
app.MapGet("/api/notifications", async (HttpContext http, NotificationRepository repo) => Results.Ok(await repo.ListAsync(http.User.GetUserId())))
   .RequireAuthorization();
app.MapGet("/api/notifications/stats", (ConnectionTracker t) => Results.Ok(new { connectedUsersOnInstance = t.Count })).RequireAuthorization();
app.Run();

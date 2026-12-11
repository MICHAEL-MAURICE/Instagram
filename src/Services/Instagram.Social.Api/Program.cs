using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Storage;
using Instagram.Contracts;
using Instagram.Social.Api;
using Instagram.Social.Data;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("social-api");
builder.Services.AddSocialData(builder.Configuration);
builder.Services.AddCassandraOutboxRelay();
builder.Services.AddTieredCaching(builder.Configuration);
builder.Services.AddObjectStorage(builder.Configuration);
builder.Services.AddRabbitMqMessaging(builder.Configuration);
builder.Services.AddSingleton<PostPublisher>();

builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.SocialUserEvents,
    RoutingKeys = [MessagingExtensions.RoutingKey<UserRegistered>()],
    Concurrency = 4
}).Handle<UserRegistered, UserRegisteredHandler>();

builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.SocialMediaEvents,
    RoutingKeys = [MessagingExtensions.RoutingKey<UploadCompleted>(), MessagingExtensions.RoutingKey<MediaProcessingCompleted>(), MessagingExtensions.RoutingKey<MediaProcessingFailed>()],
    Concurrency = 8
})
.Handle<UploadCompleted, UploadCompletedHandler>()
.Handle<MediaProcessingCompleted, MediaCompletedHandler>()
.Handle<MediaProcessingFailed, MediaFailedHandler>();

var app = builder.Build();
app.MapServiceDefaults();
app.UseAuthentication();
app.UseAuthorization();
app.MapSocial();
app.Run();

public partial class Program;

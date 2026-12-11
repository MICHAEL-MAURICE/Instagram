using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Instagram.Feed.Core;
using Instagram.Ranking.Grpc;
using Instagram.Social.Data;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("ranking-grpc", authentication: false);
// :8080 HTTP/1.1 for health + metrics, :8081 HTTP/2 cleartext (h2c) for gRPC inside the private network.
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenAnyIP(builder.Configuration.GetValue("Ranking:HttpPort", 8080), l => l.Protocols = HttpProtocols.Http1);
    k.ListenAnyIP(builder.Configuration.GetValue("Ranking:GrpcPort", 8081), l => l.Protocols = HttpProtocols.Http2);
});
builder.Services.AddGrpc(o => o.MaxReceiveMessageSize = 1024 * 1024);
builder.Services.Configure<WeightedRankingOptions>(builder.Configuration.GetSection("Ranking:Weights"));
builder.Services.Configure<RankingServiceOptions>(builder.Configuration.GetSection("Ranking"));
builder.Services.AddSocialData(builder.Configuration);
builder.Services.AddTieredCaching(builder.Configuration);
builder.Services.AddSingleton<FeatureStore>();
builder.Services.AddRabbitMqMessaging(builder.Configuration);
builder.Services.AddConsumer(new ConsumerOptions
{
    Queue = Topology.Queues.RankingFeatures,
    RoutingKeys = [MessagingExtensions.RoutingKey<PostLiked>(), MessagingExtensions.RoutingKey<CommentCreated>()],
    Concurrency = 8
}).Handle<PostLiked, FeatureUpdater>().Handle<CommentCreated, FeatureUpdater>();

var app = builder.Build();
app.MapServiceDefaults();
app.MapGrpcService<RankerService>();
app.Run();

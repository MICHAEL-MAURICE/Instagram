using Instagram.BuildingBlocks.Cassandra;
using Instagram.Feed.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Instagram.Social.Data;

public static class SocialDataExtensions
{
    public static IServiceCollection AddSocialData(this IServiceCollection services, IConfiguration cfg)
    {
        services.AddCassandra(cfg);
        services.Configure<FeedOptions>(cfg.GetSection("Feed"));
        services.Configure<FanOutOptions>(cfg.GetSection("FanOut"));
        services.Configure<CelebrityPolicyOptions>(cfg.GetSection("Celebrity"));
        services.AddSingleton<CassandraOutbox>();
        services.AddSingleton<UserRepository>();
        services.AddSingleton<GraphRepository>();
        services.AddSingleton<PostRepository>();
        services.AddSingleton<FeedRepository>();
        services.AddSingleton<MediaRepository>();
        services.AddSingleton<EngagementRepository>();
        services.AddSingleton<ReconciliationRepository>();
        services.AddSingleton<IdempotencyRepository>();
        services.AddSingleton<DeletionJobRepository>();
        services.AddSingleton<NotificationRepository>();
        services.AddSingleton<StoryRepository>();
        services.AddSingleton<MessageRepository>();
        services.AddSingleton<FeedCache>();
        services.AddSingleton<FeedRuntimeConfig>();
        services.AddSingleton<MediaUrlBuilder>();
        services.AddSingleton<PostViewBuilder>();
        return services;
    }

    public static IServiceCollection AddCelebrityDirectory(this IServiceCollection services)
    {
        services.AddSingleton<CelebrityDirectory>();
        services.AddHostedService(sp => sp.GetRequiredService<CelebrityDirectory>());
        return services;
    }

    public static IServiceCollection AddCassandraOutboxRelay(this IServiceCollection services)
    {
        services.AddHostedService<CassandraOutboxRelay>();
        return services;
    }
}

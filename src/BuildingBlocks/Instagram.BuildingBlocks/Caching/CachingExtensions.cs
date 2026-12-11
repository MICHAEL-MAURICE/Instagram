using Instagram.BuildingBlocks.Messaging;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Instagram.BuildingBlocks.Caching;

public static class CachingExtensions
{
    public static IServiceCollection AddTieredCaching(this IServiceCollection services, IConfiguration cfg)
    {
        services.Configure<RedisOptions>(cfg.GetSection("Redis"));
        services.AddSingleton<IConnectionMultiplexer>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<RedisOptions>>().Value;
            var conf = ConfigurationOptions.Parse(o.Configuration);
            conf.AbortOnConnectFail = false; // start even if Redis is down; reconnect in background
            return ConnectionMultiplexer.Connect(conf);
        });
        services.AddMemoryCache(o => o.SizeLimit = cfg.GetValue<long?>("Redis:L1SizeLimit") ?? 100_000);
        services.AddSingleton<RedisCircuit>();
        services.AddSingleton<TieredCache>();
        services.AddSingleton<IInboxStore, RedisInboxStore>();
        services.AddHealthChecks().AddCheck<RedisHealthCheck>("redis", tags: ["ready"]);
        return services;
    }
}

public sealed class RedisHealthCheck(RedisCircuit circuit) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            var latency = await circuit.Multiplexer.GetDatabase().PingAsync();
            return HealthCheckResult.Healthy($"ping {latency.TotalMilliseconds:F1}ms, circuit {circuit.State}");
        }
        // Redis is an optimisation: the service stays ready (degraded) without it.
        catch (Exception ex) { return HealthCheckResult.Degraded($"Redis unavailable, circuit {circuit.State}", ex); }
    }
}

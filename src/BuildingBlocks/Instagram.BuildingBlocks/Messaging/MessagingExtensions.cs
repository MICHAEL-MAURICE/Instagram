using Instagram.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Instagram.BuildingBlocks.Messaging;

public static class MessagingExtensions
{
    public static IServiceCollection AddRabbitMqMessaging(this IServiceCollection services, IConfiguration cfg)
    {
        services.Configure<RabbitMqOptions>(cfg.GetSection("RabbitMq"));
        services.TryAddSingleton<RabbitMqConnection>();
        services.TryAddSingleton<IEventPublisher, RabbitMqPublisher>();
        services.TryAddSingleton<ConsumerRegistry>();
        services.TryAddSingleton<IInboxStore, NoopInboxStore>();
        services.AddHealthChecks().AddCheck<RabbitMqHealthCheck>("rabbitmq", tags: ["ready"]);
        return services;
    }

    /// <summary>Registers a queue consumer handling the given event types (each must have an IEventHandler registered).</summary>
    public static ConsumerBuilder AddConsumer(this IServiceCollection services, ConsumerOptions options)
    {
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => new RabbitMqConsumerHost(
            options, sp.GetRequiredService<RabbitMqConnection>(), sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IInboxStore>(), sp.GetRequiredService<ConsumerRegistry>(),
            sp.GetRequiredService<ILogger<RabbitMqConsumerHost>>()));
        return new ConsumerBuilder(services);
    }

    public sealed class ConsumerBuilder(IServiceCollection services)
    {
        public ConsumerBuilder Handle<TEvent, THandler>() where TEvent : IIntegrationEvent where THandler : class, IEventHandler<TEvent>
        {
            services.AddScoped<IEventHandler<TEvent>, THandler>();
            services.AddSingleton(new HandlerRegistration(r => r.Register<TEvent>()));
            return this;
        }
    }

    public sealed record HandlerRegistration(Action<ConsumerRegistry> Apply);

    public static string RoutingKey<T>() where T : IIntegrationEvent => EventTypes.Of<T>().Name;
}

public sealed class RabbitMqHealthCheck(RabbitMqConnection connection) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(2000);
            var conn = await connection.GetAsync(cts.Token);
            // Degraded (not unhealthy): services keep serving reads; outboxes buffer writes while the broker is away.
            return conn.IsOpen ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded("connection closed");
        }
        catch (Exception ex) { return HealthCheckResult.Degraded("RabbitMQ unreachable", ex); }
    }
}

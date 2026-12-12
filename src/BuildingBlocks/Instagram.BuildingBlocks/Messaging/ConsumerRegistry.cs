using System.Collections.Concurrent;
using Instagram.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Instagram.BuildingBlocks.Messaging;

/// <summary>Maps event CLR types to their handler interface so one queue can carry several event types.</summary>
public sealed class ConsumerRegistry
{
    public ConsumerRegistry(IEnumerable<MessagingExtensions.HandlerRegistration> registrations)
    {
        foreach (var r in registrations) r.Apply(this);
    }

    private readonly ConcurrentDictionary<Type, Func<IServiceProvider, IIntegrationEvent, MessageContext, CancellationToken, Task>> _dispatchers = new();

    public void Register<T>() where T : IIntegrationEvent =>
        _dispatchers[typeof(T)] = (sp, evt, ctx, ct) => sp.GetRequiredService<IEventHandler<T>>().HandleAsync((T)evt, ctx, ct);

    public Task DispatchAsync(IServiceProvider sp, IIntegrationEvent evt, MessageContext ctx, CancellationToken ct) =>
        _dispatchers.TryGetValue(evt.GetType(), out var d)
            ? d(sp, evt, ctx, ct)
            // Bound to a routing key we don't handle (e.g. after a topology change): acknowledge and move on.
            : Task.CompletedTask;
}

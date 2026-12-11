using Instagram.Contracts;

namespace Instagram.BuildingBlocks.Messaging;

public interface IEventPublisher
{
    /// <summary>Publishes and waits for the broker's publisher confirmation. Throws if not confirmed.</summary>
    Task PublishAsync<T>(T evt, CancellationToken ct = default, string? correlationId = null, string? causationId = null) where T : IIntegrationEvent;

    /// <summary>Publishes a pre-built envelope (outbox relay path). Routing key = envelope type.</summary>
    Task PublishEnvelopeAsync(EventEnvelope envelope, CancellationToken ct = default);
}

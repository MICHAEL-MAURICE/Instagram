using Instagram.Contracts;

namespace Instagram.BuildingBlocks.Messaging;

public sealed record MessageContext(EventEnvelope Envelope, int Attempt, bool Redelivered, string Queue);

public interface IEventHandler<in T> where T : IIntegrationEvent
{
    Task HandleAsync(T evt, MessageContext context, CancellationToken ct);
}

/// <summary>
/// Consumer-side de-duplication ("inbox"). At-least-once delivery means a message can arrive more
/// than once; handlers in this system are written to be idempotent, and the inbox additionally
/// skips messages whose processing already completed so side-effects such as notifications and
/// counter increments are not repeated in the common redelivery case.
/// </summary>
public interface IInboxStore
{
    Task<bool> HasProcessedAsync(string consumer, Guid messageId, CancellationToken ct);
    Task MarkProcessedAsync(string consumer, Guid messageId, CancellationToken ct);
}

public sealed class NoopInboxStore : IInboxStore
{
    public Task<bool> HasProcessedAsync(string consumer, Guid messageId, CancellationToken ct) => Task.FromResult(false);
    public Task MarkProcessedAsync(string consumer, Guid messageId, CancellationToken ct) => Task.CompletedTask;
}

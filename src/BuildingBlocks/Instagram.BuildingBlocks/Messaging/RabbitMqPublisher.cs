using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Instagram.BuildingBlocks.Hosting;
using Instagram.Contracts;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using RabbitMQ.Client;

namespace Instagram.BuildingBlocks.Messaging;

/// <summary>
/// Publisher with confirms on a small channel pool. A publish only returns once the broker has
/// accepted responsibility for the message (persistent + confirmed); mandatory=true makes an
/// unroutable message an error rather than a silent drop.
/// </summary>
public sealed class RabbitMqPublisher(RabbitMqConnection connection, IHostEnvironment env) : IEventPublisher, IAsyncDisposable
{
    private readonly ConcurrentBag<IChannel> _pool = new();
    private readonly SemaphoreSlim _slots = new(connection.Options.PublisherChannels, connection.Options.PublisherChannels);
    private volatile bool _exchangeDeclared;

    public Task PublishAsync<T>(T evt, CancellationToken ct = default, string? correlationId = null, string? causationId = null) where T : IIntegrationEvent
        => PublishEnvelopeAsync(EventSerializer.Wrap(evt, env.ApplicationName, correlationId, causationId), ct);

    public async Task PublishEnvelopeAsync(EventEnvelope envelope, CancellationToken ct = default)
    {
        using var activity = Telemetry.Source.StartActivity($"publish {envelope.Type}", ActivityKind.Producer);
        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.destination", Topology.EventsExchange);
        activity?.SetTag("messaging.message_id", envelope.MessageId);
        activity?.SetTag("correlation_id", envelope.CorrelationId);

        var headers = new Dictionary<string, object?>
        {
            ["x-event-version"] = envelope.Version,
            ["x-correlation-id"] = envelope.CorrelationId
        };
        if (activity is not null)
            Propagators.DefaultTextMapPropagator.Inject(new PropagationContext(activity.Context, Baggage.Current), headers,
                static (h, k, v) => h[k] = v);

        var props = new BasicProperties
        {
            Persistent = true,
            MessageId = envelope.MessageId.ToString(),
            CorrelationId = envelope.CorrelationId,
            Type = envelope.Type,
            ContentType = "application/json",
            Timestamp = new AmqpTimestamp(envelope.OccurredAt.ToUnixTimeSeconds()),
            Headers = headers
        };
        var body = EventSerializer.SerializeEnvelope(envelope);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(connection.Options.PublishTimeoutMs);
        await _slots.WaitAsync(timeout.Token);
        IChannel? ch = null;
        try
        {
            ch = await RentAsync(timeout.Token);
            // With publisherConfirmationTrackingEnabled the call completes only after ack; nack/return throws.
            await ch.BasicPublishAsync(Topology.EventsExchange, envelope.Type, mandatory: true, basicProperties: props, body: body, cancellationToken: timeout.Token);
            Telemetry.MessagesPublished.Add(1, new KeyValuePair<string, object?>("type", envelope.Type));
            _pool.Add(ch);
            ch = null;
        }
        catch
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            if (ch is not null) { try { await ch.DisposeAsync(); } catch { /* broken channel */ } }
            throw;
        }
        finally { _slots.Release(); }
    }

    private async Task<IChannel> RentAsync(CancellationToken ct)
    {
        while (_pool.TryTake(out var pooled))
        {
            if (pooled.IsOpen) return pooled;
            try { await pooled.DisposeAsync(); } catch { /* ignore */ }
        }
        var conn = await connection.GetAsync(ct);
        var ch = await conn.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
        if (!_exchangeDeclared)
        {
            await TopologyDeclarer.DeclareExchangeAsync(ch, ct);
            _exchangeDeclared = true;
        }
        return ch;
    }

    public async ValueTask DisposeAsync()
    {
        while (_pool.TryTake(out var ch)) { try { await ch.DisposeAsync(); } catch { /* ignore */ } }
    }
}

internal static class HeaderReader
{
    public static string? GetString(IDictionary<string, object?>? headers, string key) =>
        headers is not null && headers.TryGetValue(key, out var v)
            ? v switch { byte[] b => Encoding.UTF8.GetString(b), string s => s, null => null, _ => v.ToString() }
            : null;

    public static int GetInt(IDictionary<string, object?>? headers, string key, int fallback = 0) =>
        headers is not null && headers.TryGetValue(key, out var v)
            ? v switch { int i => i, long l => (int)l, byte[] b when int.TryParse(Encoding.UTF8.GetString(b), out var p) => p, _ => fallback }
            : fallback;
}

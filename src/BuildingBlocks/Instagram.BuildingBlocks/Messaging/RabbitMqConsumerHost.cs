using System.Diagnostics;
using System.Text.Json;
using Instagram.BuildingBlocks.Hosting;
using Instagram.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Instagram.BuildingBlocks.Messaging;

/// <summary>
/// Hosts one queue consumer. Guarantees:
///  * manual acknowledgement after the handler (and inbox write) succeed: at-least-once;
///  * bounded concurrency (consumer dispatch concurrency) and prefetch = backpressure;
///  * transient failures are re-published to tiered retry queues (exponential backoff);
///  * permanent failures, poison messages and exhausted retries go to the DLQ with error headers;
///  * graceful shutdown: stop consuming, drain in-flight handlers, then close the channel;
///  * the consumer re-subscribes after broker outages (scenario 13).
/// </summary>
public sealed class RabbitMqConsumerHost(
    ConsumerOptions options,
    RabbitMqConnection connection,
    IServiceScopeFactory scopeFactory,
    IInboxStore inbox,
    ConsumerRegistry registry,
    ILogger<RabbitMqConsumerHost> logger) : BackgroundService
{
    private IChannel? _channel;
    private int _inFlight;
    private string? _consumerTag;
    private readonly string _consumerName = options.ConsumerName ?? options.Queue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SubscribeAsync(stoppingToken);
                delay = TimeSpan.FromSeconds(1);
                // Monitor the channel; if it dies without automatic recovery, resubscribe.
                while (!stoppingToken.IsCancellationRequested && _channel is { IsOpen: true })
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Consumer {Queue} disconnected; retrying in {Delay}", options.Queue, delay);
                try { await Task.Delay(delay, stoppingToken); } catch (OperationCanceledException) { break; }
                delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
            }
        }
    }

    private async Task SubscribeAsync(CancellationToken ct)
    {
        var conn = await connection.GetAsync(ct);
        if (_channel is not null) { try { await _channel.DisposeAsync(); } catch { /* ignore */ } }
        _channel = await conn.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true,
            consumerDispatchConcurrency: options.Concurrency), ct);
        await TopologyDeclarer.DeclareConsumerAsync(_channel, options, connection.Options, ct);
        await _channel.BasicQosAsync(0, options.Prefetch ?? (ushort)(options.Concurrency * 2), false, ct);

        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += (_, ea) => OnMessageAsync(ea, ct);
        _consumerTag = await _channel.BasicConsumeAsync(options.Queue, autoAck: false, consumer: consumer, cancellationToken: ct);
        logger.LogInformation("Consuming {Queue} (concurrency {Concurrency}) keys {Keys}", options.Queue, options.Concurrency, string.Join(',', options.RoutingKeys));
    }

    private async Task OnMessageAsync(BasicDeliverEventArgs ea, CancellationToken ct)
    {
        var ch = _channel!;
        Interlocked.Increment(ref _inFlight);
        var started = Stopwatch.GetTimestamp();
        var attempt = HeaderReader.GetInt(ea.BasicProperties.Headers, "x-attempt", 1);
        EventEnvelope? envelope = null;
        try
        {
            IIntegrationEvent evt;
            try
            {
                envelope = EventSerializer.DeserializeEnvelope(ea.Body.Span);
                evt = EventSerializer.DeserializePayload(envelope);
            }
            catch (Exception ex) when (ex is JsonException or UnknownEventTypeException or NotSupportedException)
            {
                logger.LogError(ex, "Poison message on {Queue}; dead-lettering", options.Queue);
                await DeadLetterAsync(ch, ea, ex, attempt, ct);
                return;
            }

            var parent = Propagators.DefaultTextMapPropagator.Extract(default, ea.BasicProperties.Headers,
                static (h, k) => HeaderReader.GetString(h, k) is { } v ? [v] : []);
            Baggage.Current = parent.Baggage;
            using var activity = Telemetry.Source.StartActivity($"consume {envelope.Type}", ActivityKind.Consumer, parent.ActivityContext);
            activity?.SetTag("messaging.system", "rabbitmq");
            activity?.SetTag("messaging.destination", options.Queue);
            activity?.SetTag("messaging.message_id", envelope.MessageId);
            activity?.SetTag("messaging.attempt", attempt);
            activity?.SetTag("correlation_id", envelope.CorrelationId);
            activity?.AddBaggage("correlation_id", envelope.CorrelationId);
            Telemetry.MessageQueueLatencyMs.Record((DateTimeOffset.UtcNow - envelope.OccurredAt).TotalMilliseconds,
                new KeyValuePair<string, object?>("queue", options.Queue));

            if (options.UseInbox && await inbox.HasProcessedAsync(_consumerName, envelope.MessageId, ct))
            {
                Telemetry.MessagesDuplicate.Add(1, new KeyValuePair<string, object?>("queue", options.Queue));
                await ch.BasicAckAsync(ea.DeliveryTag, false, ct);
                return;
            }

            try
            {
                using var _ = logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = envelope.CorrelationId, ["MessageId"] = envelope.MessageId });
                await using var scope = scopeFactory.CreateAsyncScope();
                await registry.DispatchAsync(scope.ServiceProvider, evt, new MessageContext(envelope, attempt, ea.Redelivered, options.Queue), ct);
                if (options.UseInbox) await inbox.MarkProcessedAsync(_consumerName, envelope.MessageId, ct);
                await ch.BasicAckAsync(ea.DeliveryTag, false, ct);
                Telemetry.MessagesConsumed.Add(1, new("queue", options.Queue), new("outcome", "ok"));
            }
            catch (PermanentFailureException ex)
            {
                logger.LogError(ex, "Permanent failure for {Type} {MessageId}", envelope.Type, envelope.MessageId);
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                await DeadLetterAsync(ch, ea, ex, attempt, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                await RetryOrDeadLetterAsync(ch, ea, ex, attempt, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown: requeue so another instance picks it up (unacked messages are redelivered anyway).
            try { await ch.BasicNackAsync(ea.DeliveryTag, false, requeue: true); } catch { /* channel closing */ }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled consumer failure on {Queue}; message will be redelivered", options.Queue);
            try { await ch.BasicNackAsync(ea.DeliveryTag, false, requeue: true); } catch { /* ignore */ }
        }
        finally
        {
            Telemetry.MessageHandlingMs.Record(Telemetry.ElapsedMs(started), new KeyValuePair<string, object?>("queue", options.Queue));
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private async Task RetryOrDeadLetterAsync(IChannel ch, BasicDeliverEventArgs ea, Exception ex, int attempt, CancellationToken ct)
    {
        var delays = connection.Options.RetryDelaysSeconds;
        if (attempt > delays.Length)
        {
            logger.LogError(ex, "Retries exhausted after {Attempt} attempts on {Queue}", attempt, options.Queue);
            await DeadLetterAsync(ch, ea, ex, attempt, ct);
            return;
        }
        logger.LogWarning(ex, "Handler failed (attempt {Attempt}) on {Queue}; retrying in {Delay}s", attempt, options.Queue, delays[attempt - 1]);
        var props = CopyProps(ea, attempt + 1, ex);
        await ch.BasicPublishAsync("", TopologyDeclarer.RetryQueue(options.Queue, attempt), mandatory: true, basicProperties: props, body: ea.Body, cancellationToken: ct);
        await ch.BasicAckAsync(ea.DeliveryTag, false, ct);
        Telemetry.MessagesRetried.Add(1, new KeyValuePair<string, object?>("queue", options.Queue));
    }

    private async Task DeadLetterAsync(IChannel ch, BasicDeliverEventArgs ea, Exception ex, int attempt, CancellationToken ct)
    {
        var props = CopyProps(ea, attempt, ex);
        await ch.BasicPublishAsync("", TopologyDeclarer.DeadLetterQueue(options.Queue), mandatory: true, basicProperties: props, body: ea.Body, cancellationToken: ct);
        await ch.BasicAckAsync(ea.DeliveryTag, false, ct);
        Telemetry.MessagesDeadLettered.Add(1, new KeyValuePair<string, object?>("queue", options.Queue));
    }

    private BasicProperties CopyProps(BasicDeliverEventArgs ea, int attempt, Exception ex)
    {
        var headers = ea.BasicProperties.Headers is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(ea.BasicProperties.Headers);
        headers["x-attempt"] = attempt;
        headers["x-last-error"] = Truncate($"{ex.GetType().Name}: {ex.Message}", 512);
        headers["x-original-queue"] = options.Queue;
        headers["x-failed-at"] = DateTimeOffset.UtcNow.ToString("O");
        return new BasicProperties
        {
            Persistent = true,
            MessageId = ea.BasicProperties.MessageId,
            CorrelationId = ea.BasicProperties.CorrelationId,
            Type = ea.BasicProperties.Type,
            ContentType = ea.BasicProperties.ContentType,
            Headers = headers
        };
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Stopping consumer {Queue}; draining {InFlight} in-flight messages", options.Queue, _inFlight);
        var ch = _channel;
        if (ch is { IsOpen: true })
        {
            try
            {
                // Stop deliveries first so no new work starts, then wait for in-flight handlers.
                if (_consumerTag is not null) await ch.BasicCancelAsync(_consumerTag, cancellationToken: cancellationToken);
            }
            catch (Exception ex) { logger.LogDebug(ex, "Cancel failed"); }
        }
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (Volatile.Read(ref _inFlight) > 0 && DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
            await Task.Delay(100, CancellationToken.None);
        await base.StopAsync(cancellationToken);
        if (ch is not null) { try { await ch.CloseAsync(); } catch { /* ignore */ } }
    }
}

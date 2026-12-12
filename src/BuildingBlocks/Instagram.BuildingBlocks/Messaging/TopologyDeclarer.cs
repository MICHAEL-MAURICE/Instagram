using Instagram.Contracts;
using RabbitMQ.Client;

namespace Instagram.BuildingBlocks.Messaging;

/// <summary>
/// Declares the exchange, a consumer's main queue, its retry tiers and its dead-letter queue.
/// Retry tiers are classic queues with a per-queue TTL that dead-letter back into the main queue,
/// giving exponential backoff without blocking the consumer or needing a delayed-message plugin.
/// </summary>
public static class TopologyDeclarer
{
    public static string RetryQueue(string queue, int tier) => $"{queue}.retry.{tier}";
    public static string DeadLetterQueue(string queue) => $"{queue}.dlq";

    public static async Task DeclareExchangeAsync(IChannel ch, CancellationToken ct = default) =>
        await ch.ExchangeDeclareAsync(Topology.EventsExchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: ct);

    public static async Task DeclareConsumerAsync(IChannel ch, ConsumerOptions consumer, RabbitMqOptions opts, CancellationToken ct = default)
    {
        await DeclareExchangeAsync(ch, ct);
        var mainArgs = new Dictionary<string, object?>();
        if (opts.UseQuorumQueues) mainArgs["x-queue-type"] = "quorum";
        await ch.QueueDeclareAsync(consumer.Queue, durable: true, exclusive: false, autoDelete: false, arguments: mainArgs, cancellationToken: ct);
        foreach (var rk in consumer.RoutingKeys)
            await ch.QueueBindAsync(consumer.Queue, Topology.EventsExchange, rk, cancellationToken: ct);

        for (var i = 0; i < opts.RetryDelaysSeconds.Length; i++)
        {
            await ch.QueueDeclareAsync(RetryQueue(consumer.Queue, i + 1), durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?>
                {
                    ["x-message-ttl"] = opts.RetryDelaysSeconds[i] * 1000,
                    ["x-dead-letter-exchange"] = "",
                    ["x-dead-letter-routing-key"] = consumer.Queue
                }, cancellationToken: ct);
        }
        await ch.QueueDeclareAsync(DeadLetterQueue(consumer.Queue), durable: true, exclusive: false, autoDelete: false, arguments: mainArgs, cancellationToken: ct);
    }
}

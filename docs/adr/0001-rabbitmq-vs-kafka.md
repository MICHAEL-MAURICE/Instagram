# ADR-0001: RabbitMQ vs Kafka

**Status:** Accepted

## Context
Services exchange domain events (upload completed, media processed, post published, fan-out batches, likes) and work
items (media jobs). These need durable at-least-once delivery, per-consumer retry with backoff, dead-lettering, and backpressure.
At production scale some streams are very high volume: fan-out batches (~250 messages/s of 1,000 rows each in the capacity model)
and engagement events (likes and comments at tens of thousands per second).

## Options
* **RabbitMQ** (quorum queues): per-message ack, routing by topic, TTL retry queues + DLQ with no extra components,
  priority/work-queue semantics that suit media jobs, simple operations at moderate throughput. No replay: once a message is acked it is gone.
* **Kafka** (or Amazon MSK): partitioned log, replay from offsets, very high throughput, ordering per key, consumer-group lag as a
  scaling signal. Per-message retry/DLQ must be built (retry topics), and the parallelism of a work queue is capped by partition count.

## Decision
RabbitMQ with quorum queues for all events in this implementation, behind `IEventPublisher` and the consumer host. Every producer
writes through a transactional outbox, and every consumer is idempotent (MESSAGING.md), so the broker only needs at-least-once.

## Consequences
* Retry tiers and DLQs come from broker features (TTL + dead-letter exchange); measured: S13 (broker stopped 30 s, no loss), S07 (duplicates).
* No event replay. Rebuilding a projection means re-deriving it from Cassandra, not re-reading the log.
* **Scale-out path:** move `engagement.*` (to ranking/analytics) and optionally `feed.fanout-requested` to Kafka/MSK, keyed by
  post id or viewer id. Handlers do not change; only the transport adapter does. Media jobs stay on a work queue.
* Amazon MQ for RabbitMQ (`CLUSTER_MULTI_AZ`) is the managed equivalent in Terraform.

# Messaging and delivery guarantees

Code: `src/BuildingBlocks/Instagram.BuildingBlocks/Messaging` (publisher, consumer host, topology),
`.../Outbox/OutboxRelay.cs` (PostgreSQL outbox), `src/BuildingBlocks/Instagram.BuildingBlocks.Cassandra/CassandraOutbox.cs`
(Cassandra outbox), `src/BuildingBlocks/Instagram.Contracts` (events, envelope, topology names). Broker choice: ADR-0001.

## Guarantee: at-least-once delivery with idempotent effects

**This system does not provide exactly-once delivery.** The guarantees are:

1. **No lost events after a committed write.** A state change and the event describing it commit atomically, through a transactional
   outbox (PostgreSQL transaction, or a Cassandra LOGGED batch). A relay publishes outbox rows with publisher confirms.
   If the broker is down, rows wait (S13: RabbitMQ stopped for 30 s; writes were accepted and events flowed after recovery).
2. **At-least-once consumption.** Consumers ack manually, only after the handler (and its inbox write) succeeded. A crash before the
   ack redelivers the message (S06).
3. **Duplicates are expected and harmless.** Every handler is idempotent by construction (deterministic keys, upserts,
   LWT-guarded inserts, state-machine checks). Handlers with non-idempotent side effects (counter increments, notifications) first
   claim the message id in the Cassandra `inbox` table. S07: the same processing event delivered 5×, with the same and with new
   message ids → one set of derivatives, one post, no duplicate feed rows.

The effect is "effectively once" for state, under these conditions: the inbox TTL (7 days) exceeds the retry horizon, and
duplicates with *new* message ids are absorbed by idempotent state transitions, not by the inbox. A counter increment under a new
message id is the case where that does not hold; counters are reconciled (CASSANDRA-DATA-MODEL.md).

## Envelope

```json
{ "messageId": "uuid", "type": "post.published", "version": 1, "occurredAt": "...",
  "correlationId": "...", "causationId": "...", "producer": "social-api", "payload": "{...json...}" }
```

AMQP properties: `message_id`, persistent delivery, `content_type: application/json`, header `x-attempt`. The correlation id
links HTTP request → events → consumers in logs and traces (OpenTelemetry context is propagated in headers).
Versioning: consumers ignore unknown fields; breaking changes get a new `type` or `version` and are dual-published during migration.

## Topology

Topic exchange `instagram.events`; routing key = event type. One durable **quorum queue** per consumer group
(`RabbitMq__UseQuorumQueues=true`), each with retry queues and a DLQ:

```
<queue>               main queue (quorum)
<queue>.retry.1..4    TTL 1 s, 5 s, 30 s, 120 s → dead-letter back to <queue>
<queue>.dlq           exhausted / poison / permanent failures, with error headers
```

| Queue | Consumer | Routing keys |
|---|---|---|
| `media.processing` | media-worker | `media.processing-requested` |
| `social.user-events` | social-api | `user.registered` |
| `social.media-events` | social-api | `upload.completed`, `media.processing-completed`, `media.processing-failed` |
| `fanout.coordinator` | fanout-worker (concurrency 4) | `post.published` |
| `fanout.batches` | fanout-worker (concurrency 8) | `feed.fanout-requested` |
| `fanout.graph` | fanout-worker | `graph.user-followed/unfollowed/blocked`, `post.deleted`, `graph.celebrity-status-changed` |
| `notifications.delivery` | notifications-api (16) | likes, comments, follows, DMs, media completed/failed, `notification.requested` |
| `ranking.features` | ranking-grpc | `engagement.post-liked`, `engagement.comment-created` |
| `analytics.engagement` | maintenance-worker | `engagement.post-liked`, `engagement.comment-created` |
| `maintenance.deletion` | maintenance-worker | `post.deleted`, `media.deletion-requested` |
| `maintenance.replication` | maintenance-worker | `media.processing-completed` |
| `maintenance.rewarm` | maintenance-worker | `media.rewarm-requested` |

`feed.invalidation` is defined in `Topology` but has no consumer: feed cache invalidation goes through Redis
(delete + pub/sub) and TTLs instead. It is reserved, not used.

## Consumer host behaviour

* Prefetch = 2 × concurrency, so backpressure is bounded per instance; scaling out adds consumers.
* Transient failure → re-publish to the next retry tier with `x-attempt + 1`, then ack the original (no head-of-line blocking).
  Note that `x-attempt` counts application retries; a broker redelivery after a crash keeps the same attempt number.
* Permanent failure (`PermanentFailureException`, deserialisation error, unknown type) → DLQ immediately.
* Graceful shutdown: stop consuming, drain in-flight handlers, close the channel (ECS `stopTimeout` 60 s in Terraform).
* Reconnect with exponential backoff (1 s → 30 s) after broker loss.
* DLQ replay: `POST /api/ops/dlq/{queue}/replay` (admin) moves messages back to the main queue; the dashboard shows queue depths.

## Outbox relays

* **PostgreSQL** (identity-api, upload-api): polls undispatched rows with `FOR UPDATE SKIP LOCKED`, so several instances
  relay concurrently without double claims. A failed publish stops the batch and retries with backoff. Dispatched rows are purged
  after a retention window.
* **Cassandra** (social-api): rows are written in the same LOGGED batch as the business rows, in partitions `(shard 0..15,
  unix minute)`. Each shard is owned by one relay instance through an LWT lease renewed with a TTL. The relay reads open
  minute buckets from a persisted checkpoint and seals a bucket 2 minutes after it closes, which tolerates writer clock skew. A periodic
  sweep catches late events. Rows are never deleted (TTL 7 days, TWCS), so the outbox creates no tombstones. After a relay restart,
  re-reading open buckets can publish duplicates. This is allowed by the at-least-once contract above.

## Ordering

No global ordering. RabbitMQ preserves order per queue only for a single consumer without retries, and consumers here are
concurrent. Handlers therefore never rely on order. Examples: the media state machine ignores stale transitions; a
`post.deleted` before the post's fan-out leaves feed rows that the read path filters (status check); unfollow after follow is
resolved by reading `following_by_user`, not by applying events in order.

## Kafka alternative

At production scale the high-volume streams (fan-out batches, engagement → ranking/analytics) fit a partitioned log better:
replay, consumer lag per partition, and much higher throughput per broker. ADR-0001 explains why RabbitMQ was chosen here and
how the `IEventPublisher` / consumer-host abstraction allows moving those streams to Kafka (or Amazon MSK) without changing handlers.

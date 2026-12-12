# Architecture

This is the architecture as implemented in this repository and run locally with Docker Compose. Where the
production design differs from what runs locally (multi-region, managed services, CDN), the difference is
stated. The diagrams use Mermaid; all of them are also collected in [../diagrams/DIAGRAMS.md](../diagrams/DIAGRAMS.md).

> The "Section 7 Handout Pack — Case Study: Design Instagram" was not present in the build environment.
> The design follows the requirements in the build brief, which summarises that document. See
> [../REQUIREMENTS-TRACEABILITY.md](../REQUIREMENTS-TRACEABILITY.md).

## 1. System context

```mermaid
flowchart LR
  user([Mobile / web user]) -->|HTTPS, JWT| edge[Gateway + CDN]
  admin([Operator / moderator]) -->|admin JWT| edge
  edge --> sys[[Instagram-like platform]]
  sys -->|signed media URLs| cdn[(CDN edge caches)]
  user -->|GET media| cdn
  sys -.->|optional| clam[ClamAV daemon]
  sys -.->|production| aws[(AWS: S3, ElastiCache, Amazon MQ, Aurora, EC2 Cassandra, CloudFront)]
```

## 2. Containers (what runs in `docker compose up`)

```mermaid
flowchart TB
  subgraph Edge
    GW[gateway<br/>YARP, JWT, rate limits]
    CDN[cdn<br/>nginx cache, secure_link]
    WEB[web<br/>Blazor WASM]
  end
  subgraph Services
    ID[identity-api<br/>accounts, JWT]
    UP[upload-api<br/>resumable chunks]
    SO[social-api<br/>users, graph, posts, likes,<br/>comments, stories, DMs]
    FE[feed-api<br/>hybrid feed read]
    RK[ranking-grpc<br/>gRPC scorer]
    NO[notifications-api<br/>SignalR]
  end
  subgraph Workers
    MW[media-worker<br/>scan, variants, HLS]
    FW[fanout-worker<br/>push fan-out, classifier]
    MT[maintenance-worker<br/>deletion, replication,<br/>reconciliation, ops API]
  end
  subgraph Data
    PG[(PostgreSQL<br/>identity, upload sessions,<br/>outbox)]
    CA[(Cassandra<br/>social data)]
    RD[(Redis<br/>L2 cache, feed ZSETs,<br/>config, pub/sub)]
    MQ[[RabbitMQ<br/>topic exchange]]
    OS[(RustFS S3<br/>temp, quarantine, media)]
  end
  GW --> ID & UP & SO & FE & NO & MT & WEB
  FE -->|gRPC 150 ms deadline| RK
  UP --> PG & OS
  ID --> PG
  SO & FE & FW & MW & MT --> CA
  SO & FE & FW --> RD
  UP & SO & FW & MW & MT -->|outbox / publish| MQ
  MQ --> SO & FW & MW & MT & NO & RK
  MW & MT --> OS
  CDN -->|origin| OS
```

Optional compose profiles: `full` adds `objectstore-replica` (second S3 endpoint for cross-region
replication tests) and `clamav`; `monitoring` adds Prometheus, Grafana and Jaeger. Overlays:
`docker-compose.perf.yml`, `docker-compose.replicas.yml` (second feed-api behind the gateway),
`docker-compose.chaos.yml` (fault injection), `docker-compose.cassandra-cluster.yml` (3-node RF=3 cluster).

## 3. Why each component exists, and what happens without it

| Component | Why it exists | If it is removed |
|---|---|---|
| gateway (YARP) | One ingress: JWT validation, per-user/IP rate limiting, global concurrency cap, body-size limits, header spoofing protection (strips `X-User-Id`), security headers. | Every service re-implements auth and limits; abuse reaches Cassandra directly; no single place to shed load. |
| cdn (nginx) | Media bytes never go through the app tier. Immutable keys → long cache lifetime; `proxy_cache_lock` collapses a thundering herd on a viral object to one origin fetch; `secure_link` for private media. | All media reads hit object storage (115k views/s in the capacity model would be served from origin); egress cost and origin latency dominate. |
| identity-api + PostgreSQL | Usernames/emails need a uniqueness constraint and credentials need transactional updates; a relational store does this simply. | Uniqueness would need Cassandra LWTs on every registration path; password reset/lockout logic loses transactions. |
| upload-api | Resumable, chunked, checksummed uploads with server-side session state, so mobile clients on bad networks resume instead of restarting. | Clients re-send whole files on every failure (a 100 MB video over a flaky link may never finish); no early content sniffing. |
| object storage (RustFS, S3 API) | Durable blob storage with three buckets: `ig-uploads-temp` (chunks, expire), `ig-media-quarantine` (unscanned originals, never public), `ig-media` (public derivatives). | No place for media; mixing scanned and unscanned objects in one bucket would let malware reach the CDN. |
| media-worker | CPU-heavy, failure-prone processing (scan, decode, resize, transcode, HLS) out of the request path, checkpointed per step. | Processing in the upload request ties up API threads for seconds to minutes; a crash loses the work. |
| social-api | Writes and point reads for profiles, graph, posts, likes, comments, stories, direct messages. Owns the transactional (Cassandra logged-batch) outbox for those writes. | No source of truth for social data. |
| Cassandra | Write-heavy, horizontally partitioned data with predictable single-partition reads; multi-DC replication. | Feed rows alone (246k writes/s in the capacity model, 173 TB) do not fit a single relational primary. |
| fanout-worker | Copies a regular author's post into followers' `feed_by_viewer` partitions asynchronously, in batches, with checkpoints; classifies authors as celebrities. | Feeds would be pull-only (expensive reads for users who follow many accounts) or fan-out in the post request (seconds of latency, failure on partial writes). |
| feed-api | Read path: merges pushed candidates with celebrity posts pulled on read, re-checks visibility, calls ranking, hydrates. | Clients would need to assemble feeds themselves. |
| ranking-grpc | Separately deployable scorer with its own feature store (engagement events). Runs behind a deadline and circuit breaker, so ranking can never take the feed down. | Feed is chronological only (this is exactly the fallback mode; measured in S12b). |
| Redis | L2 of the tiered cache, precomputed first-page/feed ZSETs, runtime feed config, celebrity-directory pub/sub. | Every read goes to Cassandra; measured as a degradation, not an outage (S11). |
| RabbitMQ | Durable, at-least-once delivery between services; topic exchange, per-consumer queues, retry with backoff, dead-letter queues. | Services would call each other synchronously; a slow consumer (media) would block producers (upload). See ADR-0001 for RabbitMQ vs Kafka. |
| notifications-api | Push of likes/comments/follows to connected clients (SignalR) plus a stored notification list. | Users poll for notifications. |
| maintenance-worker | Long-running workflows that are not on a request path: distributed deletion, replication to the second region, counter reconciliation, rewarm, DLQ replay, the ops/engineering API used by the dashboard. | Deleted media stay on disk and in caches; counters drift forever; no operator tooling. |
| web (Blazor WASM) | Reference client and engineering dashboard (queues, feed config, celebrity list, moderation queue). | API-only; demo requires curl. |
| Prometheus / Grafana / Jaeger | Metrics, dashboards, traces (OpenTelemetry). | No measurement of the SLOs this project claims. |

## 4. Service boundaries and data ownership

| Service | Owns (writes) | Reads | Publishes | Consumes (queue) |
|---|---|---|---|---|
| identity-api | Postgres `identity` | — | `user.registered` (Postgres outbox) | — |
| upload-api | Postgres `upload_sessions`, temp + quarantine buckets | — | `upload.completed`, `media.processing-requested` (Postgres outbox) | — |
| social-api | users, graph, posts, engagement, stories, DMs (Cassandra) | same | `post.published`, `post.deleted`, `engagement.post-liked`, `engagement.comment-created`, `graph.user-followed`, `notification.requested`, ... (Cassandra outbox) | `social.user-events`, `social.media-events` |
| media-worker | `media_by_id`, `media_processing_steps`, `moderation_queue`, `ig-media` objects | quarantine bucket | `media.processing-completed/failed`, `media.flagged` | `media.processing` |
| fanout-worker | `feed_by_viewer`, `fanout_progress`, `celebrity_accounts`, `users_by_id.celebrity_state` | followers, posts | `feed.fanout-requested`, `graph.celebrity-status-changed` | `fanout.coordinator`, `fanout.batches`, `fanout.graph` |
| feed-api | Redis feed ZSETs / first-page cache | feed, posts, graph, engagement | — | — (invalidation via Redis pub/sub and TTL) |
| ranking-grpc | in-memory engagement features | — | — | `ranking.features` |
| notifications-api | `notifications_by_user` | — | — | `notifications.delivery` |
| maintenance-worker | `deletion_jobs`, `replication_status`, `reconciliation_tasks` | everything (admin) | `media.rewarm-requested` | `maintenance.deletion`, `maintenance.replication`, `maintenance.rewarm`, `analytics.engagement` |

`Social.Data` is a shared library over one keyspace used by social-api, feed-api and the workers. This is a
deliberate trade-off (ADR-0005): the services are separately deployable and scale independently, but the
schema is a shared contract and is covered by architecture tests (`tests/Instagram.ArchitectureTests`) that
enforce which projects may reference which.

## 5. Request flows

* Upload: [UPLOAD-PROTOCOL.md](UPLOAD-PROTOCOL.md)
* Media processing: [MEDIA-PIPELINE.md](MEDIA-PIPELINE.md)
* Storage and CDN: [STORAGE-CDN.md](STORAGE-CDN.md)
* Posting, fan-out, celebrity handling, feed retrieval and ranking: [FEED.md](FEED.md)
* Data model: [CASSANDRA-DATA-MODEL.md](CASSANDRA-DATA-MODEL.md)
* Caching: [CACHING.md](CACHING.md)
* Messaging and delivery guarantees: [MESSAGING.md](MESSAGING.md)
* Capacity: [CAPACITY.md](CAPACITY.md) (methodology) and [CAPACITY-MODEL.md](CAPACITY-MODEL.md) (generated numbers)
* Availability, DR, RTO/RPO: [../operations/HA-DR.md](../operations/HA-DR.md)
* Deployment: [../operations/DEPLOYMENT.md](../operations/DEPLOYMENT.md)
* Observability: [../operations/OBSERVABILITY.md](../operations/OBSERVABILITY.md)
* Security: [../security/SECURITY.md](../security/SECURITY.md)
* Measured performance: [../performance/PERFORMANCE.md](../performance/PERFORMANCE.md)

## 6. Cross-cutting rules

1. **Nothing on a request path waits on a slow or optional dependency without a deadline.** Ranking has a 150 ms deadline
   and a breaker; Redis calls have a breaker and fall back to Cassandra; celebrity merge has a time budget.
2. **Every asynchronous effect is idempotent**, because delivery is at-least-once: deterministic object keys,
   upserts, LWT-guarded inserts, inbox dedupe for non-idempotent effects (counters, notifications). See MESSAGING.md.
3. **Visibility is re-evaluated after every cache.** A cached feed candidate or post body is never trusted for status,
   block or privacy decisions (in `Strict` mode post status is read at LOCAL_QUORUM per page).
4. **Bounded partitions.** Every Cassandra partition that can grow has a hash or time bucket (see the data model).
5. **Load shedding before collapse.** The gateway enforces per-user token buckets and a global concurrency cap;
   feed-api has a concurrency limiter that rejects with 503 rather than queueing without bound.

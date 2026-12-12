# Instagram-like distributed system (.NET 10)

A photo and video sharing platform built as an educational distributed system in C# / .NET 10. It includes:

* resumable chunked uploads
* an asynchronous media pipeline (scanning, image variants, HLS video)
* a CDN-fronted object store
* a hybrid push/pull news feed with celebrity handling
* a gRPC ranking service with graceful degradation
* Cassandra query-first data modelling
* tiered caching
* durable at-least-once messaging with outboxes, retries and dead-letter queues
* a Blazor WebAssembly client with an engineering dashboard

Everything runs locally with Docker Compose against **real** infrastructure: Cassandra, PostgreSQL, Redis, RabbitMQ and an
S3-compatible store. AWS Terraform is included and validated, but has never been applied.

> **Source document.** The design brief referred to "Section 7 Handout Pack — Case Study: Design Instagram". That document was
> not available in the build environment, so the brief's summary of it was used as the specification. See
> [docs/REQUIREMENTS-TRACEABILITY.md](docs/REQUIREMENTS-TRACEABILITY.md). This is an Instagram-*like* design and does not describe
> Instagram's internal systems.

> **Scale claims.** The system was measured on **one 4-vCPU VM** where every service, datastore and the load generator share the
> CPU. The measured ceiling is about 500–1,000 feed requests per second on that host (below). The design is horizontally
> scalable, and the capacity model in [docs/architecture/CAPACITY.md](docs/architecture/CAPACITY.md) shows what the brief's
> workload would need. **That is a calculation, not evidence that this code serves hundreds of millions of users.**

## Contents
1. [Problem and requirements](#problem-and-requirements)
2. [Architecture](#architecture)
3. [Technology choices](#technology-choices)
4. [Key design decisions](#key-design-decisions)
5. [Repository structure](#repository-structure)
6. [Running locally](#running-locally)
7. [Demo walkthrough](#demo-walkthrough)
8. [API overview](#api-overview)
9. [Testing](#testing)
10. [Performance](#performance)
11. [Resilience](#resilience)
12. [Limitations and future work](#limitations-and-future-work)
13. [Documentation map](#documentation-map)

## Problem and requirements

**Functional requirements:**
* register and log in
* profiles, public or private accounts, follow requests, block
* upload photos and videos (large files, resumable)
* posts with captions, likes and comments
* a personalised feed of followed accounts
* notifications
* 24-hour stories and direct messages (extensions beyond the core case study)
* post and media deletion

**Non-functional requirements:**
* **Read-heavy feed:** the brief assumes 500 M DAU and about 100 M uploads per day.
* **Latency:** low feed-read latency through precomputed feeds and caches.
* **Availability:** availability is favoured over strict consistency for feeds and counters. Identity, privacy and ownership
  need stronger consistency.
* **Durability:** media and accepted writes must survive failures.
* **Resilience:** degraded operation when Redis, ranking, the broker or a Cassandra node fails.
* **Celebrity load:** accounts with large follower counts must not cause write storms.
* **Security:** authentication and authorisation everywhere, private media, upload hardening.

The worked calculations (QPS, bandwidth, storage, fan-out, cache size, cost) are in
[docs/architecture/CAPACITY.md](docs/architecture/CAPACITY.md) and the generated
[CAPACITY-MODEL.md](docs/architecture/CAPACITY-MODEL.md) (`tools/Instagram.CapacityPlanner`).

## Architecture

```mermaid
flowchart LR
  C[Blazor client] -->|JWT| GW[YARP gateway]
  C -->|media GET| CDN[nginx CDN cache]
  CDN --> OS[(S3: RustFS)]
  GW --> ID[identity-api] --> PG[(PostgreSQL)]
  GW --> UP[upload-api] --> PG
  UP --> OS
  GW --> SO[social-api] --> CA[(Cassandra)]
  GW --> FE[feed-api] --> CA
  FE --> RD[(Redis)]
  FE -->|gRPC| RK[ranking-grpc]
  GW --> NO[notifications-api / SignalR]
  UP & SO -->|outbox| MQ[[RabbitMQ]]
  MQ --> MW[media-worker] --> OS
  MQ --> FW[fanout-worker] --> CA
  MQ --> MT[maintenance-worker]
  MQ --> NO
```

There are 13 deployable components: gateway, web, identity-api, upload-api, social-api, feed-api, ranking-grpc,
notifications-api, media-worker, fanout-worker, maintenance-worker, the load generator and the capacity planner.

* **Upload.** Upload sessions live in PostgreSQL. Chunks are written to a temporary bucket, assembled by multipart copy, and
  handed to processing through a transactional outbox.
* **Media.** The media worker scans, strips metadata, produces WebP/JPEG sizes or HLS renditions, and promotes them to
  permanent deterministic keys.
* **Posts and fan-out.** Posts are written to Cassandra together with a Cassandra outbox row. The fan-out worker pushes post
  ids into followers' feed partitions in bounded, checkpointed batches. Celebrities are not fanned out: their posts are merged
  at read time.
* **Feed read.** feed-api merges the precomputed feed with recent celebrity posts and applies visibility (blocks, privacy,
  deletion, moderation). It then ranks over gRPC with a 150 ms deadline, falls back to chronological order, and returns
  cursor-paginated pages of CDN URLs.

Every component, why it exists and what breaks without it: [docs/architecture/ARCHITECTURE.md](docs/architecture/ARCHITECTURE.md).
All 11 diagrams (context, containers, dependencies, upload, media, regular post, celebrity post, feed retrieval, deletion,
multi-region, failure and recovery): [docs/diagrams/DIAGRAMS.md](docs/diagrams/DIAGRAMS.md).

## Technology choices

| Concern | Choice | Why |
|---|---|---|
| Services | ASP.NET Core minimal APIs, .NET 10 | One runtime; native OpenTelemetry, rate limiting, gRPC and SignalR |
| Edge | YARP | In-process .NET reverse proxy with JWT validation, rate limits, active health checks |
| Social data | Apache Cassandra 5 | Write-heavy, partition-per-query model, tunable consistency, multi-DC replication |
| Transactional data | PostgreSQL + EF Core | Unique usernames, credentials, upload sessions and the outbox need ACID transactions |
| Cache | Redis + `IMemoryCache` (L1/L2) | Shared hot data, feed ZSETs, pub/sub for invalidation and real-time signals |
| Messaging | RabbitMQ quorum queues | Per-message acks, TTL retry tiers and DLQs, routing; Kafka compared per workload in [ADR-0001](docs/adr/0001-rabbitmq-vs-kafka.md) |
| Objects | S3 API (RustFS locally, S3 in AWS) | Multipart uploads, lifecycle rules, replication ([ADR-0006](docs/adr/0006-rustfs-replacing-minio.md)) |
| CDN | nginx (local), CloudFront (Terraform) | Cache keys, `secure_link` signed URLs, purge |
| Media | SkiaSharp, FFmpeg | Real resizing and transcoding; EXIF stripped by re-encoding |
| Internal RPC | gRPC | Typed, deadline-propagating calls for ranking |
| Real time | SignalR (Redis backplane) | Feed, notification and message signals to the browser |
| Observability | OpenTelemetry, Serilog, Prometheus, Grafana, Jaeger | Traces across HTTP and RabbitMQ, RED and USE metrics |
| Tests | xUnit, Testcontainers, NetArchTest, custom open-model load generator (HdrHistogram) | Real dependencies; latency measured from the intended send time |
| Infra | Docker Compose, Terraform (AWS), GitHub Actions | Local parity; multi-region design validated without spending money |
| Front end | Blazor WebAssembly | Same language as the back end; chunked uploader in C# |

## Key design decisions

The ADRs are in [docs/adr/](docs/adr/README.md).
* Hybrid feed: push for regular accounts, pull for celebrities ([ADR-0003](docs/adr/0003-hybrid-feed.md)). The classifier uses
  hysteresis and grace periods, with two-phase Promoting/Demoting states so posts are never missed during a transition
  ([ADR-0004](docs/adr/0004-two-phase-celebrity-states.md)).
* Follower partitions use bucket doubling, so a celebrity's followers never form one unbounded partition
  ([ADR-0002](docs/adr/0002-follower-bucket-doubling.md)).
* At-least-once delivery everywhere, with idempotent consumers, inbox dedupe and deterministic keys.
  **Exactly-once is not claimed** ([docs/architecture/MESSAGING.md](docs/architecture/MESSAGING.md)).
* Strict per-request visibility is the default; a cached mode is available as a measured trade-off
  ([ADR-0009](docs/adr/0009-strict-vs-cached-visibility.md)).
* A small admission limiter on feed-api bounds tail latency under overload, at the price of shedding earlier
  ([ADR-0010](docs/adr/0010-feed-admission-limiter.md)).

## Repository structure

```
src/
  BuildingBlocks/   Instagram.BuildingBlocks (messaging, outbox, caching, storage, hosting), .Cassandra, Instagram.Contracts (events)
  Gateway/          Instagram.Gateway (YARP)
  Services/         Identity.Api, Upload.Api, Social.Api + Social.Data, Feed.Api + Feed.Core, Ranking.Grpc, Notifications.Api
  Workers/          Media.Worker + Media.Processing, FanOut.Worker, Maintenance.Worker
  Web/              Instagram.Web (Blazor WebAssembly + /ops dashboard)
tests/              UnitTests, ArchitectureTests, IntegrationTests (Testcontainers), EndToEndTests, ResilienceTests
benchmarks/         Instagram.LoadGenerator, run-benchmarks.sh, Results/ (raw JSON of every run)
tools/              Instagram.CapacityPlanner
infrastructure/     docker/, nginx/, cassandra/, rabbitmq/, redis/, monitoring/ (Prometheus, Grafana), terraform/ (AWS)
scripts/            dev-secrets.sh, build-images.sh, redeploy.sh, test-report.py, bench-summary.py
docs/               architecture/, adr/, diagrams/, operations/, security/, testing/, performance/
docker-compose*.yml base stack + overlays: perf, replicas, chaos, cassandra-cluster
```

## Running locally

**Requirements:** Docker with Compose v2, about 8 GB RAM for the base stack, and the .NET 10 SDK to build or run the tests and
load generator.

1. Generate local, random credentials in `.env`. The file is git-ignored and nothing secret is committed.

   ```bash
   scripts/dev-secrets.sh
   ```

2. Build the images (multi-stage Dockerfile; `--prebuilt` publishes on the host first, which is faster).

   ```bash
   scripts/build-images.sh
   ```

3. Start the stack.

   ```bash
   docker compose up -d
   ```

4. Open http://localhost:8080 (gateway and web app). Media is served by the CDN at http://localhost:8088.

Compose profiles and overlays:

| Command | Adds |
|---|---|
| `docker compose up -d` | minimal stack: every service, one node per datastore |
| `docker compose --profile full up -d` | ClamAV and a replica object store (cross-region replication target) |
| `docker compose --profile monitoring up -d` | Prometheus (`127.0.0.1:9090`), Grafana (`127.0.0.1:3000`, dashboard "Instagram overview"), Jaeger (`127.0.0.1:16686`) |
| `-f docker-compose.cassandra-cluster.yml` | 3-node Cassandra, RF 3 |
| `-f docker-compose.perf.yml` | relaxed per-user edge limits, fan-out and media worker tuning |
| `-f docker-compose.replicas.yml` | a second feed-api behind the gateway |
| `-f docker-compose.chaos.yml` | fault hooks used by the resilience tests |

The admin user is seeded from `ADMIN_USERNAME` / `ADMIN_PASSWORD` in `.env`. It is needed for `/ops`, moderation decisions and
the feed runtime configuration.

## Demo walkthrough

1. Register two users in the web app (A and B). Make B follow A.
2. As A, upload a large photo or video. Pause it, reload the page, and resume: the client asks the server for missing chunks
   and sends only those. Processing status changes from Queued to Processing to Ready. A video gets 720/480/360p HLS.
3. Publish a post with a caption. B's feed shows it within a few seconds, and a SignalR "new posts" signal appears.
4. As B, like and comment. A gets real-time notifications.
5. Seed a synthetic graph with celebrities: `benchmarks/run-benchmarks.sh seed`. Then log in as admin, open `/ops`, and switch
   the feed strategy between Push, Pull and Hybrid. The dashboard shows queue depths, fan-out progress, cache hit ratios,
   ranking fallbacks and feed timings.
6. Delete the post. The media is removed from the object store (and from the replica, with the `full` profile) and purged from
   the CDN. The deletion job steps are visible at `/api/ops/deletions/{mediaId}`.

## API overview

All routes go through the gateway at `:8080`. All of them except `/api/auth/*` need `Authorization: Bearer <jwt>`. Errors are
RFC 7807 problem details.

| Area | Routes |
|---|---|
| Auth | `POST /api/auth/register`, `POST /api/auth/login`, `GET /api/auth/me` |
| Uploads | `POST /api/uploads/initiate`, `PUT /api/uploads/{id}/chunks/{n}`, `GET /api/uploads/{id}/status`, `POST /api/uploads/{id}/complete`, `DELETE /api/uploads/{id}` |
| Users and graph | `GET/PUT /api/users/me`, `GET /api/users/{idOrUsername}`, `POST/DELETE /api/users/{id}/follow`, `POST/DELETE /api/users/{id}/block`, `GET /api/users/{id}/followers`, `GET /api/users/{id}/following`, `GET /api/users/me/follow-requests`, `POST .../follow-requests/{id}/approve` and `/reject` |
| Posts | `POST /api/posts`, `GET/DELETE /api/posts/{id}`, `GET /api/users/{id}/posts`, `POST/DELETE /api/posts/{id}/likes`, `GET/POST /api/posts/{id}/comments`, `GET /api/media/{id}` |
| Feed | `GET /api/feed?cursor=`, `GET/PUT /api/feed/admin/config`, `GET /api/feed/admin/celebrities` |
| Stories and DMs | `POST /api/stories`, `GET /api/stories/tray`, `POST /api/messages`, `GET /api/conversations`, `GET /api/conversations/{id}/messages` |
| Notifications | `GET /api/notifications`, SignalR hub `/hubs/notifications` |
| Admin and ops | `GET /api/admin/moderation`, `POST /api/admin/moderation/{mediaId}/{decision}`, `GET /api/ops/summary`, `GET /api/ops/queues`, `POST /api/ops/dlq/{queue}/replay`, `POST /api/ops/reconcile`, `GET /api/ops/deletions/{mediaId}`, `GET /api/ops/replication/{mediaId}` |

The upload protocol, with every status code, is in [docs/architecture/UPLOAD-PROTOCOL.md](docs/architecture/UPLOAD-PROTOCOL.md).

## Testing

Final run, on the final code and images (2026-12-12):

| Suite | What it covers | Passed / total |
|---|---|---|
| Unit | Core logic | 72 / 72 |
| Architecture | Dependency and data-access rules | 12 / 12 |
| Integration | Testcontainers with real Cassandra, PostgreSQL, Redis, RabbitMQ and RustFS | 32 / 32 |
| End-to-end and contract/security | Against the running stack | 19 / 19 |
| Resilience | Failure injection with Docker | 8 / 9 (S14 skipped: opt-in) |
| Resilience, S14 alone | 3-node Cassandra cluster | 1 / 1 |

That is **144 distinct tests passed, 0 failed**. All 20 mandatory scenarios passed. `dotnet list package --vulnerable` reports no
known-vulnerable packages.

* The 20 mandatory scenarios (S01–S20) each record Passed, Failed or Not Executed with measurements.
* Counts and the latest results: [docs/testing/TEST-RESULTS.md](docs/testing/TEST-RESULTS.md).
* Strategy and commands: [docs/testing/TESTING.md](docs/testing/TESTING.md).

## Performance

All numbers come from [docs/performance/PERFORMANCE.md](docs/performance/PERFORMANCE.md), and the raw JSON of every run is in
`benchmarks/Results/`. They were measured on one 4-vCPU / 16 GB VM shared by all containers and the load generator. The VM
rebooted during the session, and later runs are about 2× slower: they form a separate "epoch" and are compared only with each
other.

* **Maximum sustainable feed throughput** (SLO p99 ≤ 500 ms, errors ≤ 1 %): **1,000 rps** before the reboot and
  **500–600 rps** after it. With cached visibility, 1,250 rps met the SLO before the reboot.
* **At 5,000 and 10,000 rps offered**, the host saturates. Goodput stays at about 720–745 rps, the rest is shed with 503/429, and
  at 10k the generator itself could not send about 95 k requests. Those rates are overload tests, not sustained throughput.
* **Bottleneck:** CPU on the shared host. Cassandra and feed-api each use more than one core.
* **Hybrid vs push vs pull at 400 rps:** p99 55 / 48 / 144 ms. Pull's reads are about 3× the cost; push makes a celebrity post
  write 50,000 feed rows.
* **A second feed-api replica on the same 4 cores lowered the sustainable rate (500 → 300 rps).** There was no spare CPU for it to
  use. Scaling out needs separate hardware, and that was not available to measure.
* **Soak, 300 rps for 10 minutes:** 180,000 requests, 0 errors, p99 112 ms, no drift.
* **Optimisations measured:** a likes-by-user reverse index (p99 106.8 → 69.2 ms) and a smaller admission limiter (overload p99
  2.9 s → 0.7 s).

## Resilience

All of the following were executed against the running stack:
* **Redis paused:** the feed is served from Cassandra. In 3 runs, 0 % / 0.65 % / 0.77 % of requests were shed as 503 and p99 was
  0.1–1.1 s. The breaker closed 1.5–2.5 s after Redis returned.
  * The final runs uncovered two bugs, both fixed: a 1 s Redis timeout that saturated the feed limiter, and connection-teardown
    exceptions that escaped the circuit as HTTP 500s ([CACHING.md](docs/architecture/CACHING.md)).
* Ranking down: chronological fallback.
* RabbitMQ restart: no lost events.
* Media-worker crash mid-job: resumes from checkpoints.
* One of three Cassandra nodes down: LOCAL_QUORUM still succeeds. With two nodes down, quorum writes fail fast while ONE-level
  feed reads continue.
* Object-store outage: uploads fail cleanly and recover.

See [docs/operations/HA-DR.md](docs/operations/HA-DR.md) for per-layer RTO/RPO targets and the multi-region design.

## Limitations and future work

* **Measured scale is a single host.** Multi-node and multi-region behaviour is designed (Terraform) and partly tested
  (3-node Cassandra), not measured at scale. There was only one load generator.
* **Malware scanning and moderation are demo implementations by default** (EICAR/PE signatures, filename keywords). They are
  **not production protection**. ClamAV is wired up behind the `full` profile; a real moderation service is needed.
* **Delivery guarantees:** at-least-once only. There is no automatic re-trigger sweep for work lost before its outbox row was
  written, and reconciliation repairs counters and orphans only.
* **Identity:** HS256 JWT with a shared key, no refresh tokens or OIDC. There is no account deletion or data export (GDPR).
* **Not done:** Cassandra partition-size and compaction-backlog metrics (needs an exporter); Aurora Global Database and
  cross-region Cassandra networking in Terraform; replication of quarantined objects; digest-pinned images.
* **Ranking** uses hand-tuned weights, not a trained model.
* **Future work:**
  * gateway-level adaptive admission control
  * Kafka for the analytics and event-replay workload
  * per-region fan-out
  * CDN rewarming driven by access logs
  * automated UI tests

Full status: [docs/IMPLEMENTATION-STATUS.md](docs/IMPLEMENTATION-STATUS.md).

## Documentation map

| Topic | Document |
|---|---|
| Requirements traceability | [docs/REQUIREMENTS-TRACEABILITY.md](docs/REQUIREMENTS-TRACEABILITY.md) |
| Implementation status | [docs/IMPLEMENTATION-STATUS.md](docs/IMPLEMENTATION-STATUS.md) |
| Architecture and components | [docs/architecture/ARCHITECTURE.md](docs/architecture/ARCHITECTURE.md) |
| Upload protocol | [docs/architecture/UPLOAD-PROTOCOL.md](docs/architecture/UPLOAD-PROTOCOL.md) |
| Media pipeline | [docs/architecture/MEDIA-PIPELINE.md](docs/architecture/MEDIA-PIPELINE.md) |
| Storage, CDN, erasure coding | [docs/architecture/STORAGE-CDN.md](docs/architecture/STORAGE-CDN.md) |
| Feed, fan-out, celebrities, ranking | [docs/architecture/FEED.md](docs/architecture/FEED.md) |
| Cassandra data model | [docs/architecture/CASSANDRA-DATA-MODEL.md](docs/architecture/CASSANDRA-DATA-MODEL.md) |
| Caching | [docs/architecture/CACHING.md](docs/architecture/CACHING.md) |
| Messaging and delivery guarantees | [docs/architecture/MESSAGING.md](docs/architecture/MESSAGING.md) |
| Capacity | [docs/architecture/CAPACITY.md](docs/architecture/CAPACITY.md) |
| HA / DR | [docs/operations/HA-DR.md](docs/operations/HA-DR.md) |
| Deployment | [docs/operations/DEPLOYMENT.md](docs/operations/DEPLOYMENT.md) |
| Observability | [docs/operations/OBSERVABILITY.md](docs/operations/OBSERVABILITY.md) |
| Security | [docs/security/SECURITY.md](docs/security/SECURITY.md) |
| Testing | [docs/testing/TESTING.md](docs/testing/TESTING.md) |
| Performance | [docs/performance/PERFORMANCE.md](docs/performance/PERFORMANCE.md) |
| Diagrams | [docs/diagrams/DIAGRAMS.md](docs/diagrams/DIAGRAMS.md) |
| ADRs | [docs/adr/README.md](docs/adr/README.md) |

License: [MIT](LICENSE).

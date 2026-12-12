# Requirements traceability

> **Source document not available.** The "Section 7 Handout Pack — Case Study: Design Instagram" (81 sections) was referenced
> by the build brief but was **not present in the build environment** and could not be read. Its 81 sections could therefore not be
> mapped one by one. This matrix traces the requirements as stated in the build brief, which summarises the document (workload
> figures, architecture, flows, mandatory scenarios), using the brief's section numbers. Where the brief was silent, decisions are
> recorded as ADRs. The design is an educational Instagram-like architecture, **not** a description of Instagram's internal
> infrastructure.

Status legend:
* **Done**: implemented and exercised by an automated test or measured run in this repository.
* **Done (untested)**: implemented, but no automated test covers it.
* **Partial**: implemented with a documented gap.
* **Design only**: expressed in Terraform or docs, not executed.
* **Not done**: not implemented.

## §4 Scale and capacity

| Requirement | Component | Location | Evidence | Status | Limitations |
|---|---|---|---|---|---|
| Workload calculations (avg/peak, bandwidth, storage, derivatives, CDN/origin, feed storage, fan-out, queues, partitions, cache, capacity, cost) | capacity planner | `tools/Instagram.CapacityPlanner`, `docs/architecture/CAPACITY-MODEL.md`, `CAPACITY.md` | generated output, 4 scenarios | Done | theoretical; costs are list-price estimates |
| Configurable assumptions (video share, peak factor, retention, compression, CDN hit) | planner | `assumptions.json` | scenarios `photo-heavy`, `peak-x5`, `low-cdn-hit` | Done | — |
| Separate theory from measurement; no billion-user claim | docs | `CAPACITY.md`, `PERFORMANCE.md` | — | Done | — |

## §5–6 Stack and architecture

| Requirement | Component | Location | Evidence | Status | Limitations |
|---|---|---|---|---|---|
| .NET 10 / C# for all custom services | all | `src/` | build | Done | — |
| YARP gateway | gateway | `src/Gateway` | security tests | Done | — |
| Cassandra primary social store; PostgreSQL + EF Core where transactional | Social.Data, identity, upload | `src/Services/*` | integration tests | Done | — |
| Redis + IMemoryCache | TieredCache | `BuildingBlocks/Caching` | integration, S11 | Done | — |
| RabbitMQ; RabbitMQ-vs-Kafka comparison per workload | messaging | `BuildingBlocks/Messaging`, ADR-0001 | S07, S13 | Done | Kafka not implemented (scale-out path documented) |
| S3-compatible local storage | RustFS | compose, ADR-0006 | integration, S15 | Done | RustFS instead of MinIO |
| NGINX CDN locally; CloudFront in Terraform | cdn | `infrastructure/nginx`, `terraform/modules/cdn` | S16, S17, S19 | Done / Design only (CloudFront) | — |
| Imaging library; FFmpeg | media | `Workers/Instagram.Media.Processing` (SkiaSharp, ffmpeg) | unit tests, S01 | Done | — |
| gRPC internal | ranking | `Services/Instagram.Ranking.Grpc` | S12b | Done | — |
| SignalR | notifications | `Services/Instagram.Notifications.Api` | S13 (like notification after recovery) | Done | — |
| Identity + JWT | identity | `Services/Instagram.Identity.Api` | security tests | Partial | HS256 shared key, no OIDC/refresh tokens |
| Resilience library | — | own breakers/backoff in BuildingBlocks; `Microsoft.Extensions.Http.Resilience` on HTTP clients | S11, S12b | Done | custom breakers instead of Polly for Redis/ranking |
| Serilog, OpenTelemetry, Prometheus, Grafana | ServiceDefaults, monitoring | `Hosting/ServiceDefaults.cs`, `infrastructure/monitoring` | metric names checked against live `/metrics` | Done | dashboard not rendered in this session |
| xUnit, Testcontainers, custom load generator | tests, benchmarks | `tests/`, `benchmarks/` | runs | Done | — |
| Docker, Compose, Terraform, GitHub Actions, Blazor | infra, web | repo root, `infrastructure`, `.github`, `src/Web` | compose runs, `terraform validate` | Done / Design only (Terraform apply, CI on GitHub) | CI not run on GitHub |
| Independently deployable components for gateway, identity, profiles, graph, upload, media workers, storage, posts, feed, fan-out, ranking, engagement, notifications, stories, DMs, analytics, cleanup, web, load testing | 13 deployables | `src/*`, compose | E2E | Done | profiles, graph, posts, engagement, stories and DMs share social-api (ADR-0005), by workload rather than one service per noun |

## §7 Resumable upload

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| 5 endpoints (initiate, chunk, status, complete, cancel) | `Upload.Api/Program.cs`, `UploadService.cs` | contract test, S01–S05 | Done | — |
| Persistent sessions, configurable chunk size, ~1 MB default | PostgreSQL `upload_sessions`, `UploadOptions` | integration | Done | gateway body limit caps chunks at 8 MiB |
| Parallel + sequential chunks, adaptive concurrency | server limiter (8/user); web `ChunkedUploader` AIMD; load generator | benchmark `upload-11mb-parallel{1,4,8}` | Done | — |
| Out-of-order arrival, duplicate-safe retries, concurrent retry | chunk PK + hash-in-key | integration `OutOfOrderChunksAssembleIntoTheExactOriginal`, S03 | Done | — |
| Ownership validation | `UploadService` | S18 | Done | — |
| Per-chunk + final integrity | SHA-256 | S01, unit | Done | — |
| Missing-chunk detection, progress, status | `MissingRanges` | S04, unit | Done | — |
| Expiry, cancellation, automatic cleanup | `UploadSweeper`, DELETE, temp lifecycle (Terraform) | S04 (cancel) | Done (untested: expiry sweep) | — |
| Concurrent completion protection, idempotent completion | conditional claim + deterministic key | code, S01 | Done | no dedicated concurrent-complete test |
| Streaming, bounded memory | pooled chunk buffer, multipart assembly | S01 (100 MB) | Done | — |
| Multipart minimum handling | staging in temp bucket, 8 MiB parts | integration | Done | — |
| Restart without losing progress | state in PG + S3 | S05 | Done | — |
| Reliable handoff to processing (DB/broker failure) | PostgreSQL outbox in the completion transaction | S13, integration outbox tests | Done | — |

## §8 Media pipeline

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| Lifecycle Uploaded→Queued→Processing→Ready/Failed/Flagged; API never waits | `MediaProcessingHandler` | S01, S08 | Done | — |
| Real resizing, 5 sizes + thumbnail, WebP + JPEG | `ImagePipeline` | unit, S08 | Done | — |
| Video transcoding, thumbnails, adaptive quality (HLS) | `VideoPipeline` | S01 (720/480/360p + HLS) | Done | single queue for images and video |
| Metadata extraction, EXIF/GPS removal | probe + re-encode | unit `ReencodingStripsExifAndGps` | Done | — |
| Malware scanning | ClamAV / demo scanner | unit (EICAR, embedded PE) | Partial | default demo scanner is **not** protection; ClamAV path not run in tests |
| Moderation integration + review states | `IModerationProvider`, moderation queue, admin decision endpoint | unit `DemoModerationIsLabelledAsNonProduction` | Partial | demo keyword provider is **not** moderation |
| Deterministic derivative ids, permanent promotion | `MediaUrls.VariantKey` | S07 | Done | — |
| Progress, retries, DLQ, poison handling | consumer host retry tiers | integration DLQ test | Done | — |
| Idempotent processing, crash recovery, safe reprocessing | checkpoints + state machine | S06, S07 | Done | — |
| Independent worker scaling | compose `--scale`, ECS backlog autoscaling | Design only (autoscaling) | Partial | worker-count benchmark not executed |
| No duplicate posts/derivatives/feed entries on retry | idempotency keys, deterministic keys, upserts | S07, S08 | Done | — |

## §9 Storage and CDN

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| Separate temp/quarantine/permanent; deterministic keys; originals + derivatives | buckets, `MediaUrls` | integration, S01 | Done | — |
| Cacheable URLs, CDN cache-key design | nginx `/m/` | S16 | Done | — |
| Signed URLs for private media | nginx `secure_link`, `MediaUrls.SignedUrl` | S19, unit | Done | `/m/` URL issued while public stays valid (S19) |
| Hot/cold/archive lifecycle | Terraform `storage.tf` | `terraform validate` | Design only | RustFS doesn't run transitions |
| Rewarming | `maintenance.rewarm` handler | S16 (cache behaviour) | Done (untested: rewarm handler) | archive restore latency not measured |
| Cross-region replication + status tracking | Terraform CRR; replication worker + `replication_status` | — | Partial | replica origin not running in S15; quarantine not replicated |
| Invalidation, origin failover | `ICdnInvalidator`, nginx backup upstream, CloudFront origin group | S17 (purge in 2.29 s) | Partial | failover to replica not exercised |
| Orphan reconciliation | `ReconciliationJobs.SweepOrphansAsync` | — | Done (untested) | — |
| Distributed deletion | `DeletionHandlers`, `deletion_jobs` | S17 | Done | — |
| APIs return references, not bytes | feed/post DTOs | contract tests | Done | — |
| Erasure coding documented | `STORAGE-CDN.md` | — | Done (doc) | — |

## §10 Hybrid feed

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| Pull, push, hybrid; runtime selectable | `FeedOptions`, `FeedRuntimeConfig`, admin API | S10, benchmarks `strategy-*`, `fanout-comparison-v2` | Done | — |
| Regular flow: durable post, event, paginated followers, bounded batches, async jobs, feed inserts, cache segments, lightweight notifications | social-api outbox, `FanOutCoordinator`, batch handler, `FeedSignalRelay` | S08, integration | Done | — |
| Fan-out retries, bounded concurrency, checkpointing, idempotency, recovery | `fanout_progress`, consumer host | S07 | Done | coordinator-crash scenario not separately tested |
| Celebrity flow: durable post, recent-post store + cache, no fan-out, merge-on-read | `celebrity_recent_posts`, `celeb:` cache | S09, fan-out comparison | Done | — |
| Configurable classification (followers, frequency × active ratio, queue pressure) | `CelebrityClassifier` | unit tests | Partial | cache performance and read-merge cost are not inputs |
| Safe transitions | Promoting/Demoting (ADR-0004) | unit `FansOutAndPulledFlagsCoverTransitionsWithoutGaps` | Done | — |
| Read flow: load, identify celebrities, bounded pull, merge, dedupe, filter, metadata, rank, cursor, CDN URLs | `FeedService` | unit (cursor, visibility), S08–S10, S19 | Done | — |
| No stale-cache visibility leaks | per-request visibility re-check | S19, unit | Done | — |

## §11 Ranking

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| Separate component, configurable algorithms (chronological, weighted) | ranking-grpc, `Ranking.cs` | unit, S12a | Done | hand-tuned weights; no ML model (none fabricated) |
| Signals: recency, affinity, engagement, kind preference, popularity, availability/safety | `WeightedRanking`; visibility before ranking | unit | Done | — |
| Timeouts, feature cache, fallback, degradation | 150 ms deadline, breaker, `FeatureStore` | S12b, benchmark `ranking-*` | Done | — |

## §12 Cassandra

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| Query-specific tables (profiles, posts, posts by author/bucket, followers by user/bucket, following, feed by viewer/bucket, celebrity recent, media, comments by post/bucket, likes, engagement counters) | `schema.cql` | integration, arch test (documented queries) | Done | `following_by_user` is not bucketed (bounded by the 7,500 follow limit; documented) |
| Per-table documentation (queries, keys, order, size, buckets, TTL, CL, replication, compaction, hotspots, amplification, repair) | `CASSANDRA-DATA-MODEL.md` | — | Done | sizes are estimates |
| Celebrity partitions bounded | follower bucket doubling (ADR-0002) | unit, integration paging | Done | — |
| Reconciliation for partial denormalised failures | `reconciliation_tasks`, logged batches | integration | Done | counters eventually correct only |
| No unbounded queries / ALLOW FILTERING | arch tests | arch tests | Done | — |
| Stronger consistency for auth/privacy/ownership | LOCAL_QUORUM, LWT, PG for identity | S14 | Done | — |
| Schema init + multi-DC config | `SchemaMigrator`, Terraform user data, replication placeholders | S14 (RF 3 cluster) | Done / Design only (multi-DC) | cross-region peering not modelled |

## §13 Caching

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| CDN, L1, Redis, precomputed feed, celebrity cache, post cache, ranking-feature cache, first-page cache | `CACHING.md` | integration, benchmarks | Done | — |
| Cache-aside, invalidation, TTL + jitter, stampede/coalescing, hot keys, bounded growth, negative caching, recovery, Redis outage | TieredCache, SingleFlight, RedisCircuit | integration tests, S11, S16 | Done | profile cache has no explicit invalidation |
| Hit ratios; cold vs warm | feed diagnostics | `cold-cache-300rps`, `warm-cache-300rps` | Done | — |

## §14 Social features

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| Registration/auth, profiles, follow/unfollow, public/private + requests, block/unblock | identity, social-api | E2E, security tests | Done | — |
| Photo/video posts with captions, likes/unlikes, comments, history, personalised feed | social-api, feed-api | E2E, integration | Done | — |
| Notifications, real-time feed signal | notifications-api (SignalR, Redis pub/sub) | S13 | Done | — |
| Stories (24 h TTL), direct messaging (**extensions** to the original design) | `stories_by_author`, `conversations_by_user`, `messages_by_conversation` | — | Done (untested) | no E2E test; no read receipts or typing indicators |
| Post and media deletion | deletion workflow | S17 | Done | account deletion not implemented |

## §15 Events and reliability

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| Explicit event contracts (all suggested events) | `Contracts/Events.cs` | unit, arch | Done | `feed.fanout-batch-completed` is defined; the `feed.invalidation` queue is reserved and unused |
| Durable messaging, confirms, acks, at-least-once, idempotent consumers, dedupe, outbox (PG + Cassandra), inbox | BuildingBlocks | integration, S07, S13 | Done | at-least-once, not exactly-once (MESSAGING.md) |
| Backoff, DLQ, versioning, correlation, backpressure, bounded concurrency, graceful shutdown, replay, recovery | consumer host, ops API | integration | Done | — |

## §16 HA and degradation

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| Survive instance, upload, worker, Redis, RabbitMQ, Cassandra node, ranking, object-store failures | — | S05, S06, S11, S12b, S13, S14, S15 | Done | — |
| AZ and region failure | Terraform | — | Design only | not deployed |
| Health/readiness/liveness, timeouts, breakers, retries, bulkheads, rate limits, load shedding, backpressure | ServiceDefaults, gateway, limiter | security tests, limiter benchmarks | Done | — |
| RTO/RPO per layer | `HA-DR.md` | — | Done (doc) | targets, not measured |

## §17 Security

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| AuthN/AuthZ, session ownership, resource auth, private access, JWT, gateway protection, rate limits, size limits, signature validation | gateway, services | security tests, S18, S19 | Done | — |
| Malware scanning, secure processing, malicious upload patterns, metadata stripping | media | unit | Partial | demo scanner by default |
| Secret management, audit logging, TLS, encryption at rest, secure defaults, dependency scanning | `.env` generation, Secrets Manager, audit logs, Terraform | vulnerable-package check | Partial | no internal TLS/mTLS locally; JWT HS256 |

## §18 Observability

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| OTel across request and event lifecycle; trace one upload end to end | ServiceDefaults, RabbitMQ header propagation | — | Done (untested: no automated trace assertion) | — |
| Throughput, errors, percentiles, upload, queue, media, fan-out, feed, merge, cache, ranking fallback, Cassandra latency, CPU/memory/GC/thread pool | `OBSERVABILITY.md`, runtime + process instrumentation | live `/metrics` | Done | — |
| Cassandra partition sizes, compaction backlog, disk/network | — | — | Not done | needs a Cassandra JMX/Prometheus exporter; not included |

## §19 Frontend

| Requirement | Location | Evidence | Status | Limitations |
|---|---|---|---|---|
| Login/registration, profiles, follow, uploads with progress, pause/resume, interrupted recovery, processing status, feed with infinite scroll, likes/comments, stories, messaging, real-time notifications, quality selection | `src/Web/Instagram.Web` | manual use earlier in the session | Done (untested) | no automated UI tests |
| Connection-aware preloading | `PostCard.razor` (`preload="metadata"`, quality "auto") | — | Partial | does not read the Network Information API |
| Engineering dashboard (strategy, paths, queues, cache, processing, timing, degradation, load results) | `/ops` page + maintenance ops API | — | Partial | load-test results are in docs, not shown live |

## §20 Testing

| Requirement | Evidence | Status |
|---|---|---|
| Unit, integration (real deps), architecture, contract, E2E, concurrency, security, failure injection | `docs/testing/TEST-RESULTS.md` | Done |
| Load, stress, spike | `PERFORMANCE.md` | Done |
| Soak | `PERFORMANCE.md` | see that document for the executed duration |
| 20 mandatory scenarios with recorded results | `docs/testing/results/scenarios/` | Done (all 20 executed; S14 opt-in) |

## §21 Performance

| Requirement | Evidence | Status | Limitations |
|---|---|---|---|
| Synthetic users, configurable skewed graph, regular + celebrity, upload sizes, read-heavy, mixed, constant arrival, ramps, spikes, long runs, cold/warm | `benchmarks/Instagram.LoadGenerator` | Done | one generator instance (single host) |
| Comparisons: strategies, Cassandra vs Redis reads, cold/warm, sequential/parallel uploads, ranking on/off | `PERFORMANCE.md` | Done | — |
| Comparisons: sync vs async media processing, fan-out batch sizes, worker counts, replica counts | `PERFORMANCE.md` | see that document (some Not Executed) | single 4-vCPU host |
| 100 / 1k / 5k / 10k rps; max sustainable throughput; bottlenecks; optimise and re-run | ramp results | Done | load generator shares the host |
| Raw outputs, configuration, hardware, versions, scripts | `benchmarks/Results`, `run-benchmarks.sh` | Done | — |

## §22–23 Infrastructure and docs

| Requirement | Evidence | Status | Limitations |
|---|---|---|---|
| Compose with health checks, volumes, init; profiles (minimal, full, monitoring, multi-node Cassandra, perf, chaos) | `docker-compose*.yml` | Done | — |
| Terraform AWS (network, hosting, Redis, RabbitMQ, Cassandra, S3, CloudFront, observability, multi-region), validated | `infrastructure/terraform` | Design only (validated) | never applied |
| README, docs set, 11 Mermaid diagrams, ADRs, component rationale | `README.md`, `docs/` | Done | — |
| GitHub delivery to a new private repository | — | Blocked | repository creation returned 403; delivered on branch `claude/eager-dijkstra-rtx1wi` of the existing repository |

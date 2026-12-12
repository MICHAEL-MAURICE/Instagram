# Diagrams

All diagrams are Mermaid and render on GitHub. Several also appear next to the text that explains them.

1. [System context](#1-system-context)
2. [Containers](#2-containers)
3. [Service dependencies](#3-service-dependencies)
4. [Resumable upload](#4-resumable-upload-sequence)
5. [Media pipeline](#5-media-pipeline)
6. [Regular post](#6-regular-post)
7. [Celebrity post](#7-celebrity-post)
8. [Hybrid feed retrieval](#8-hybrid-feed-retrieval)
9. [Distributed deletion](#9-distributed-deletion)
10. [Multi-region](#10-multi-region)
11. [Failure and recovery](#11-failure-and-recovery)

## 1. System context

```mermaid
flowchart LR
  user([Mobile / web user]) -->|HTTPS + JWT| gw[API gateway]
  user -->|GET media| cdn[(CDN)]
  ops([Operator / moderator]) -->|admin JWT| gw
  gw --> platform[[Instagram-like platform<br/>services, workers, data stores]]
  platform -->|origin| cdn
  platform -.->|optional| clam[ClamAV]
  platform -.->|production| aws[(AWS managed services)]
```

## 2. Containers

```mermaid
flowchart TB
  subgraph Edge
    GW[gateway YARP]
    CDN[cdn nginx]
    WEB[web Blazor WASM]
  end
  subgraph Services
    ID[identity-api]
    UP[upload-api]
    SO[social-api]
    FE[feed-api]
    RK[ranking-grpc]
    NO[notifications-api]
  end
  subgraph Workers
    MW[media-worker]
    FW[fanout-worker]
    MT[maintenance-worker]
  end
  subgraph Data
    PG[(PostgreSQL)]
    CA[(Cassandra)]
    RD[(Redis)]
    MQ[[RabbitMQ]]
    OS[(RustFS / S3)]
  end
  GW --> ID & UP & SO & FE & NO & MT & WEB
  FE --> RK
  ID & UP --> PG
  UP --> OS
  SO & FE & FW & MW & MT --> CA
  SO & FE & FW & RK --> RD
  UP & ID & SO & FW & MW & MT --> MQ
  MQ --> SO & FW & MW & MT & NO & RK
  MW & MT --> OS
  CDN --> OS
```

## 3. Service dependencies

Solid = synchronous on the request path (with timeout); dashed = asynchronous via RabbitMQ. Criticality: what breaks if the dependency is down.

```mermaid
flowchart LR
  GW[gateway] -->|required| ID[identity-api]
  GW --> UP[upload-api] & SO[social-api] & FE[feed-api]
  FE -->|optional, 150 ms deadline, breaker| RK[ranking-grpc]
  FE -->|required| CA[(Cassandra)]
  FE -->|optional, breaker| RD[(Redis)]
  SO -->|required| CA
  SO -->|optional| RD
  UP -->|required| PG[(PostgreSQL)]
  UP -->|required for chunks| OS[(object storage)]
  ID -->|required| PG
  UP -.->|outbox| MQ[[RabbitMQ]]
  SO -.->|outbox| MQ
  MQ -.-> MW[media-worker] & FW[fanout-worker] & MT[maintenance-worker] & NO[notifications-api] & RK
  MW --> OS & CA
  FW --> CA & RD
```

| If down | Effect |
|---|---|
| ranking-grpc | chronological feed (S12b) |
| Redis | slower feed (Cassandra), no outage (S11) |
| RabbitMQ | writes accepted, async effects delayed (S13) |
| object storage | cached media served; new uploads/processing fail cleanly (S15) |
| Cassandra quorum | social writes fail fast; feed reads at LOCAL_ONE survive (S14) |
| media-worker | uploads complete; media stays Queued until workers return (S06) |

## 4. Resumable upload sequence

```mermaid
sequenceDiagram
  autonumber
  participant C as Client
  participant U as upload-api
  participant P as PostgreSQL
  participant T as temp bucket
  participant Q as quarantine bucket
  C->>U: POST /initiate {size, type, sha256}
  U->>P: session (24 h)
  U-->>C: 201 sessionId, chunkSize, totalChunks
  loop up to 8 parallel
    C->>U: PUT /chunks/n + X-Chunk-Sha256
    U->>T: chunk object (key includes hash)
    U->>P: chunk row (PK session,n)
    U-->>C: 200 (or duplicate)
  end
  Note over C,U: network drop / server restart
  C->>U: GET /status
  U-->>C: missingRanges
  C->>U: PUT missing chunks only
  C->>U: POST /complete
  U->>P: claim (conditional UPDATE)
  U->>Q: multipart assemble + whole-file SHA-256
  U->>P: Completed + outbox(media.processing-requested) in one tx
  U-->>C: 200 mediaId
```

## 5. Media pipeline

```mermaid
flowchart LR
  E[media.processing-requested] --> S{status}
  S -- Ready --> RP[re-publish completion]
  S -- Flagged/Deleted --> X[no-op]
  S -- else --> D[download + re-hash]
  D --> V[magic bytes]
  V --> SC[malware scan]
  SC -- infected --> F[Failed permanent]
  SC --> K{kind}
  K -- image --> I[decode, orient, 8 variants]
  K -- video --> VI[3 renditions, HLS, poster, thumbs]
  I & VI --> CK[(checkpoint per step)]
  CK --> M{moderation}
  M -- allow --> R[Ready + media.processing-completed]
  M -- review --> FL[Flagged + PendingReview]
```

## 6. Regular post

```mermaid
sequenceDiagram
  participant C as Client
  participant S as social-api
  participant CA as Cassandra
  participant MQ as RabbitMQ
  participant F as fanout-worker
  participant R as Redis
  C->>S: POST /api/posts (Idempotency-Key)
  S->>CA: LOGGED BATCH post rows + outbox
  S-->>C: 201
  S->>MQ: post.published (relay)
  MQ->>F: coordinator: page followers by bucket, checkpoint
  F->>MQ: feed.fanout-requested × pages
  MQ->>F: batch: 1,000 feed rows (LOCAL_ONE, idempotent)
  F->>R: ZADD warm feeds
```

## 7. Celebrity post

```mermaid
sequenceDiagram
  participant S as social-api
  participant CA as Cassandra
  participant MQ as RabbitMQ
  participant F as fanout-worker
  participant FE as feed-api (all instances)
  S->>CA: post rows + celebrity_recent_posts (TTL 14 d) + outbox
  S->>MQ: post.published {state: Celebrity}
  MQ->>F: coordinator
  F->>CA: author's own feed row
  F->>FE: invalidate celeb:{author} (Redis + pub/sub)
  Note over F: no follower fan-out
  FE->>CA: next reader pulls recent posts (cached L1 3 s / L2 60 s)
```

## 8. Hybrid feed retrieval

```mermaid
flowchart TB
  A[GET /api/feed] --> B{first page cached?}
  B -- yes --> W[window of candidate ids]
  B -- no --> P1[push: Redis ZSET → Cassandra feed_by_viewer]
  B -- no --> P2[pull: followed celebrities' recent posts]
  P1 & P2 --> M[merge, de-dup, chronological window]
  M --> W
  W --> V[visibility re-check: status, privacy, blocks]
  V --> RK{ranking within 150 ms?}
  RK -- yes --> H[hydrate + CDN URLs]
  RK -- no / breaker open --> CH[chronological] --> H
  H --> O[page + cursor + diagnostics]
```

## 9. Distributed deletion

```mermaid
sequenceDiagram
  autonumber
  participant C as Author
  participant S as social-api
  participant CA as Cassandra
  participant MQ as RabbitMQ
  participant M as maintenance-worker
  participant F as fanout-worker
  participant OS as object storage (primary + replica)
  participant CDN as CDN
  C->>S: DELETE /api/posts/{id}
  S->>CA: status=Deleted (LOCAL_QUORUM) + outbox(post.deleted) in one logged batch
  S->>S: evict post:{id}, celeb:{author}
  S-->>C: 204 (hidden from reads immediately: visibility check)
  MQ->>F: post.deleted → invalidate post / celeb / author feed caches
  MQ->>M: post.deleted → publish media.deletion-requested per media item
  MQ->>M: media.deletion-requested
  M->>CA: deletion_job (steps_done = {})
  M->>CA: mark-deleted ✓
  M->>OS: delete-primary (prefix) ✓
  M->>OS: delete-replica ✓
  M->>OS: delete-original (quarantine) ✓
  M->>CDN: purge-cdn ✓
  Note over M: each step recorded only after success; crash → resume at first missing step
```

## 10. Multi-region

```mermaid
flowchart TB
  U[Users] --> R53{Route 53 failover}
  U --> CF[CloudFront origin group]
  R53 -->|primary| A[Region A: ALB + ECS, 3 AZ]
  R53 -.->|health check fails| B[Region B: warm stack]
  CF --> SA[(S3 A)]
  CF -.->|5xx / 404| SB[(S3 B)]
  SA -- CRR RTC --> SB
  A --> CA[(Cassandra DC A, RF 3)]
  B --> CB[(Cassandra DC B, RF 3)]
  CA <-. multi-DC replication .-> CB
  A --> PA[(Aurora A)] & MA[[MQ A]] & RA[(Redis A)]
  B --> MB[[MQ B]] & RB[(Redis B)]
```

## 11. Failure and recovery

```mermaid
stateDiagram-v2
  [*] --> Healthy
  Healthy --> Degraded: Redis down (breaker opens after 3 failures)
  Healthy --> Degraded: ranking down (chronological fallback)
  Healthy --> Degraded: broker down (outbox buffers)
  Healthy --> Degraded: 1 Cassandra replica down (quorum holds)
  Healthy --> Shedding: overload (limiter 503 / gateway 429)
  Degraded --> Healthy: half-open probe succeeds / broker back, relay drains / node back + hints + repair
  Shedding --> Healthy: load below capacity
  Degraded --> Unavailable: Cassandra quorum lost (writes fail fast)
  Unavailable --> Healthy: nodes return, repair
  Healthy --> Recovering: worker crash (message unacked)
  Recovering --> Healthy: redelivery, checkpointed steps skipped
```

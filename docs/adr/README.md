# Architecture decision records

| # | Decision | Status |
|---|---|---|
| [0001](0001-rabbitmq-vs-kafka.md) | RabbitMQ (quorum queues, outbox) for inter-service events; Kafka as the scale-out path for high-volume streams | Accepted |
| [0002](0002-follower-bucket-doubling.md) | Follower partitions hash-bucketed with a per-account bucket count that only doubles | Accepted |
| [0003](0003-hybrid-feed.md) | Hybrid feed: push for regular authors, pull (merge-on-read) for celebrities | Accepted |
| [0004](0004-two-phase-celebrity-states.md) | Two-phase celebrity transitions (Promoting / Demoting) with hysteresis | Accepted |
| [0005](0005-shared-social-data-keyspace.md) | One shared `Social.Data` library and keyspace for social-api, feed-api and workers | Accepted (with known trade-off) |
| [0006](0006-rustfs-replacing-minio.md) | RustFS instead of MinIO as the local S3-compatible store | Accepted |
| [0007](0007-cassandra-self-managed-vs-keyspaces.md) | Self-managed Apache Cassandra on EC2 rather than Amazon Keyspaces | Accepted |
| [0008](0008-likes-by-user-reverse-index.md) | `likes_by_user` reverse index for "has the viewer liked these posts" | Accepted (measured) |
| [0009](0009-strict-vs-cached-visibility.md) | Strict vs Cached visibility as a runtime switch; Strict is the default | Accepted |
| [0010](0010-feed-admission-limiter.md) | Small feed-api concurrency limiter (128 permits + 64 queued) | Accepted (measured) |

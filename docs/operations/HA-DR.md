# High availability, disaster recovery, RTO and RPO

## Topology (production design, Terraform; validated, never applied)

* **Two regions, active/standby with a warm secondary.** The primary region serves reads and writes. The secondary runs a smaller
  copy of every service (reads + DR) and scales up on failover. Route 53 failover records with a health check on `/health/ready` of the
  primary ALB.
* **Three AZs per region**: ECS services spread across AZs; NAT gateway per AZ; Cassandra ASG per AZ (rack = AZ); ElastiCache
  cluster mode with one replica per shard and Multi-AZ failover; Amazon MQ `CLUSTER_MULTI_AZ` (3 brokers); Aurora PostgreSQL with
  2 instances (writer + reader in different AZs), 14-day backups, deletion protection.
* **Cassandra**: one logical cluster, a datacenter per region, `NetworkTopologyStrategy {primary: 3, secondary: 3}`, `LOCAL_*`
  consistency. Cross-region peering for gossip is **not** modelled in the Terraform (see limitations).
* **Media**: S3 CRR of `m/` to the secondary bucket (RTC 15 min); CloudFront origin group fails over from the primary to the
  secondary bucket on 5xx/403/404.

```mermaid
flowchart TB
  U[Users] --> R53{Route 53<br/>failover + health check}
  U --> CF[CloudFront<br/>origin group]
  R53 -->|primary| A1[ALB + ECS, region A, 3 AZ]
  R53 -.->|on failure| A2[ALB + ECS, region B, warm]
  CF -->|primary origin| S1[(S3 media A)]
  CF -.->|failover| S2[(S3 media B)]
  S1 -- CRR RTC 15 min --> S2
  A1 --> C1[(Cassandra DC A<br/>RF 3)]
  A2 --> C2[(Cassandra DC B<br/>RF 3)]
  C1 <-. async multi-DC replication .-> C2
  A1 --> P1[(Aurora PG A)]
  A1 --> Q1[[Amazon MQ A]]
  A2 --> Q2[[Amazon MQ B]]
  A1 --> RD1[(ElastiCache A)]
  A2 --> RD2[(ElastiCache B)]
```

## RTO / RPO per layer

The targets are design targets. They were **not** measured in a cloud environment; the local experiments that support the
mechanisms are named in the right-hand column.

| Layer | Failure | RPO | RTO (target) | Mechanism | Local evidence |
|---|---|---|---|---|---|
| **Metadata: Cassandra** | 1 node | 0 | 0 (no interruption) | RF 3, LOCAL_QUORUM tolerates 1 replica down | S14: 100/100 ops OK with 1 of 3 down |
| | 2 nodes of one replica set | 0 for acknowledged writes | until a node returns; reads of re-derivable data (feed) continue at LOCAL_ONE | quorum writes fail fast (UnavailableException) rather than weaken | S14: 30/30 quorum ops failed fast (p50 0.7 ms), 30/30 LOCAL_ONE feed reads OK |
| | AZ | 0 | 0 | rack-aware placement, one replica per AZ | design |
| | region | cross-DC replication lag (typically < 1 s; unbounded under partition until repair) | DNS failover (health check 3 × 30 s) + scale-up of the warm stack: ~5–15 min | secondary DC already holds all data; LOCAL_QUORUM there | not measured |
| **Metadata: PostgreSQL** (accounts, upload sessions, outbox) | instance / AZ | 0 (Aurora storage is 6-way across 3 AZs) | ~30–60 s Aurora failover | Aurora writer failover to reader | not measured |
| | region | **up to the last backup snapshot (≤ 24 h)**: snapshots are regional and no cross-region copy or Global Database is configured | hours (restore) | gap; fix: Aurora Global Database (RPO ~1 s, RTO ~1 min) | not measured |
| **Object storage** | AZ / device | 0 | 0 | S3 11 nines, multi-AZ | — |
| | region | ≤ 15 min for 99.99 % of objects (RTC SLA) for variants; **originals not replicated** | CloudFront origin failover: seconds per request; uploads need the secondary region's upload path | CRR + origin group | S15: cached objects served during origin outage; uncached fail fast (504 in 2 s); replica failover not exercised |
| **Messaging: RabbitMQ / Amazon MQ** | broker node | 0 for confirmed messages (quorum queues replicate to a majority) | seconds (leader election) | quorum queues, publisher confirms | — |
| | broker outage | 0: producers keep writing to the outbox | until the broker is back; relays drain the backlog | transactional outbox | S13: broker stopped 30 s, writes accepted, events delivered after recovery |
| | region | in-flight queue contents are lost; **state is not**: outbox rows not yet relayed are re-published from the database in the surviving region (Cassandra outbox; the PostgreSQL outbox only if PostgreSQL survives, see above). Messages that were already relayed but not yet consumed are lost with the broker; re-triggering that work from state is **not implemented** (see runbook step 5) | as region RTO | regional brokers, not replicated by design | — |
| **Cache: Redis** | node / full loss | n/a (cache) | 0 functional; latency rises until warm | breaker → Cassandra fallback | S11: Redis paused, service continued; cold-start measured (CACHING.md) |
| **Compute: services/workers** | task / AZ | 0 (stateless) | seconds (ALB health checks, ECS replacement) | ≥ 2 tasks across AZs, graceful drain | S05 upload-api restart, S06 worker crash, S12b ranking down |

## Runbooks (summary)

* **Cassandra node lost:** replace the instance (ASG); the new node bootstraps with `replace_address_first_boot`; then
  `nodetool repair -pr` on the replacement. Repair runs routinely within `gc_grace_seconds` (CASSANDRA-DATA-MODEL.md).
* **Region failover:** (1) Route 53 fails the API over automatically on health-check failure; (2) scale the secondary ECS services to
  primary size (autoscaling does this on load; a manual bump shortens RTO); (3) promote PostgreSQL (restore or Global Database
  failover); (4) the relays and consumers in the secondary start draining their outboxes; (5) re-trigger work whose messages
  died with the primary broker: media in `Queued`/`Processing` without progress, and posts whose `fanout_progress` is incomplete.
  **This sweep is not implemented**; today the maintenance worker's reconciliation only repairs counters and removes orphaned objects.
  Media can be re-queued by an operator; fan-out gaps are partly hidden because readers also pull recent posts of Promoting/Demoting
  authors, but regular authors' posts would be missing from pushed feeds until re-fanned out.
* **DLQ growth:** alert `DeadLetterQueueNonEmpty`; inspect the error headers in the dashboard; fix; `POST /api/ops/dlq/{queue}/replay`.
* **Hot partition / overload:** alerts on feed p99 and queue backlog. Switch the feed to `Cached` visibility, lower
  celebrity thresholds (the classifier also does this automatically under queue pressure), scale feed-api, or shed load at the gateway.

## Limitations

* Multi-region is designed and expressed in Terraform but has never been deployed. No RTO/RPO number above is measured in a cloud.
* Cross-region Cassandra networking (peering/TGW, seeds across regions, inter-DC encryption) is not in the Terraform.
* No Aurora cross-region replication (Global Database) is configured.
* Quarantine originals are not cross-region replicated.
* No automatic re-trigger of in-flight work lost with a regional broker.
* Locally, a "region" is simulated only for object storage (`objectstore-replica` in the `full` profile), and that path was not running in S15.

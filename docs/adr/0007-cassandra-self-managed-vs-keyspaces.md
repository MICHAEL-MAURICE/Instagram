# ADR-0007: Self-managed Cassandra vs Amazon Keyspaces

**Status:** Accepted

## Context
Production on AWS can run Apache Cassandra on EC2 (self-managed) or use Amazon Keyspaces (serverless, CQL-compatible).

## Comparison
| Concern | Self-managed Cassandra | Amazon Keyspaces |
|---|---|---|
| LWT (`IF NOT EXISTS`) used for likes, user creation, outbox leases | full support | supported, with different cost and latency |
| Logged batches (business rows + outbox atomically) | full support | supported with limits (batch size, statement types) |
| Counters (`post_counters`, `user_counters`) | supported | supported; cannot share a table with other columns (same as Cassandra) |
| Compaction strategy per table (TWCS for TTL feeds, LCS for profiles) | user-controlled | not configurable (managed storage) |
| Multi-region | NetworkTopologyStrategy, LOCAL_* consistency | multi-Region replication (active-active) |
| Operations | repair, upgrades, capacity, JVM tuning: on us | none |
| Cost model | instances + EBS | per request + storage; hot feed writes at ~250k rows/s are expensive per request |

## Decision
Self-managed Cassandra on EC2 in Terraform (`modules/region/data.tf`): one ASG per AZ (rack = AZ), RF 3 per region, `GossipingPropertyFileSnitch`.
The data model relies on TWCS + TTL for its largest table and on predictable LWT/batch semantics. At the projected write volume a
per-request price is unattractive.

## Consequences
We own repairs, upgrades and node replacement (runbooks in HA-DR.md). Keyspaces stays a valid choice for smaller tables
(profiles, DMs) if operational load must shrink. The repositories use only CQL features available in both.

**Not implemented:** cross-region Cassandra peering (VPC peering / Transit Gateway and seed lists across regions) is not modelled in Terraform.

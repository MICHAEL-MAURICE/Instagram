# ADR-0009: Strict vs Cached visibility

**Status:** Accepted

## Context
Every feed page must hide deleted, moderated or private posts and blocked authors. The post status lookups are the largest group
of Cassandra reads per page (~19 per request in Strict mode).

## Decision
A runtime switch:
* **Strict** (default): post rows are read from Cassandra at LOCAL_QUORUM for every page. No staleness beyond replication.
* **Cached**: post rows come from the tiered cache (L1 5 s, L2 10 min) with event-driven invalidation on delete and moderation. If an
  invalidation is lost, staleness is bounded by the L1 TTL plus the L2 TTL. Relationship checks (follow, block) are evaluated per request in both modes.

## Evidence
* S19: deleted post hidden from feed in 0.01 s in both modes (the invalidation path works).
* 500 rps: Strict p50 11.8 / p99 68.1 ms; Cached p50 5.8 / p99 96.3 ms (first run) and p50 4.5 / p99 29.2 ms (second run, warm).
  Cached met the SLO up to 1,250 rps, the highest rate tried before the host reboot.

## Consequences
Strict is the safe default for a product where a deleted or privatised post must disappear immediately. Cached is an operator
choice under load, with a documented staleness bound.

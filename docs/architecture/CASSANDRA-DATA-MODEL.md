# Cassandra data model

Schema: [`infrastructure/cassandra/schema.cql`](../../infrastructure/cassandra/schema.cql), applied by `SchemaMigrator`
(idempotent `IF NOT EXISTS`, `CL=ALL` for DDL so schema agreement is reached before services start).
Data access: `src/Services/Instagram.Social.Data` (prepared statements, per-statement consistency, `ig_cassandra_query_ms`
histogram labelled by statement name).

## Principles

1. **Query-first.** Each table answers one access pattern with a single-partition read, or a bounded multi-partition read
   (a fixed number of buckets). No `ALLOW FILTERING`; no secondary indexes or materialized views on request paths.
2. **Every growing partition is bucketed.** Hash buckets for unbounded fan-in (followers, likes); time buckets for append-only
   timelines (posts, feeds, comments, messages). Target: ≤ ~50k rows and ≤ ~10 MB per partition.
3. **Consistency by data class.** Source-of-truth and relationship data use `LOCAL_QUORUM` (RF=3 → read-your-writes within a
   DC, survives one replica down per DC). Re-derivable or best-effort data (feed rows, counts for display, media progress) uses
   `LOCAL_ONE`. Uniqueness uses LWT (`SERIAL` / `LOCAL_SERIAL`) only where needed (user creation, like idempotency, outbox leases).
4. **Multi-table writes are atomic where they must be.** Denormalised copies of one fact are written in a `LOGGED BATCH`
   together with the outbox row (the batchlog guarantees that all mutations eventually apply). Counter updates cannot be
   batched with regular mutations; they are reconciled (see below).
5. **TTL instead of deletes for transient data**, so queue-like tables do not accumulate tombstones; TWCS for time-ordered TTL data.

Replication: local single node `{'datacenter1':1}`; S14 3-node cluster `{'dc1':3}`; production
`NetworkTopologyStrategy {'us-east':3, 'eu-west':3}` with `LOCAL_*` consistency (each region is served by its own replicas).

Production sizes below come from the capacity model ([CAPACITY-MODEL.md](CAPACITY-MODEL.md)) and are estimates, not measurements.

## Tables

### users_by_id / users_by_username
* **Queries:** profile by id (every hydration, cached L1 30 s / L2 10 min); username → id (login, deep links).
* **Keys:** `user_id` / `username` (single-row partitions).
* **Size:** ~300 B per user; 2 B users ≈ 0.6 TB × RF.
* **CL:** writes LOCAL_QUORUM. `CreateAsync` uses LWT `IF NOT EXISTS` on `users_by_id` so a redelivered `user.registered` never
  overwrites later profile edits; `users_by_username` is a plain upsert. Username **uniqueness is enforced in PostgreSQL** by
  identity-api (unique index; concurrent registrations of one name → exactly one 201, the rest 409, security test).
* **Compaction:** LCS (read-heavy, updated in place).
* **Hotspots:** celebrity profiles are hot but tiny; absorbed by L1/L2 cache.
* `celebrity_state`, `follower_buckets` live here (see ADR-0002, ADR-0004).

### user_counters, post_counters
* **Queries:** followers/following/posts for a profile; likes/comments for a page of posts.
* **Keys:** `user_id` / `post_id`. Counter tables (Cassandra requires counters in their own table).
* **CL:** increments LOCAL_QUORUM; reads LOCAL_ONE (display only).
* **Amplification / correctness:** counter increments are **not idempotent**. A retried increment can double count, and an
  increment that fails after a successful like row under-counts. Mitigations: increments run only after the LWT that proves the
  like/follow row was actually inserted; failures are recorded in `reconciliation_tasks`; the maintenance worker
  recounts from the source rows (`followers_by_user` partitions, `likes_by_post` buckets). Counters are therefore *eventually
  correct*, not exact at every instant.
* **Hotspots:** a viral post's counter partition is a write hotspot (all increments hit one partition, i.e. one replica set).
  At extreme rates the production approach is sharded counters (N sub-rows summed on read) or buffering increments in Redis and
  flushing periodically. **Not implemented**; documented limit.

### followers_by_user
* **Query:** page through followers of X (fan-out, follower list).
* **Key:** `((user_id, bucket), follower_id)`, `bucket = hash(follower_id) mod B`, where `B = users_by_id.follower_buckets`
  at follow time. B is a power of two that **only doubles** (1 → 2 → … → 4096) as an account grows (ADR-0002): rows written
  with the old B stay valid because `hash mod B_old` is always < B_new, so readers just enumerate `0..B-1`. The bucket used is
  stored in `following_by_user.follower_bucket`, so unfollow deletes the exact row without rehashing.
* **Size:** target ≤ 50k rows (~4 MB) per partition; a 100M-follower account has 4,096 buckets × ~24k rows.
* **CL:** follow/unfollow are LOCAL_QUORUM logged batches (both directions + outbox).
* **Compaction:** LCS. Follows are mostly inserts, but unfollows create tombstones in wide partitions and LCS keeps reads bounded.
* **Repair:** follower count reconciliation reads `COUNT(*)` per bucket (bounded, background).

### following_by_user
* **Query:** who X follows (pull/merge, privacy checks, "does viewer follow author").
* **Key:** `(user_id, followee_id)`. One partition per user, bounded by the 7,500 follow limit.
* **CL:** LOCAL_QUORUM read in Strict visibility; cached 10 s L1 / 5 min L2 in Cached mode.

### celebrity_accounts
* **Query:** all accounts currently served by pull. Loaded into memory by every feed-api instance (refresh 10 s + pub/sub).
* **Key:** `(bucket, user_id)` with 16 hash buckets (small partitions; full scan = 16 reads).

### follow_requests_by_target, blocks_by_user
* Pending requests for private accounts; blocks in both directions (one partition read of the viewer answers "is there a block").

### posts_by_id
* **Query:** hydrate a post (feed, deep links). **Key:** `post_id` (timeuuid). Single-row partition.
* **Size:** ~1 KB with the denormalised `media_json` variant manifest (no join to media at read time); 100M posts/day ≈ 36 TB/yr × RF.
* **CL:** LOCAL_QUORUM writes; reads LOCAL_QUORUM in Strict mode (status is security-relevant: deleted/moderated posts).
* **Compaction:** LCS.
* **Hotspot:** viral post rows are read-hot; Cached visibility and L1 absorb them.

### posts_by_author
* **Query:** author's posts newest-first (profile grid, pull strategy, backfill, celebrity merge fallback).
* **Key:** `((author_id, bucket), post_id DESC)`, `bucket = unix_days / 30`. Readers walk back a bounded number of buckets.
* **Compaction:** TWCS, 30-day windows (data arrives in time order; old windows are never rewritten).

### celebrity_recent_posts
* **Query:** the latest N posts of a celebrity for merge-on-read (`LIMIT 20`). **Key:** `(author_id, post_id DESC)`.
* **TTL:** 14 days, which keeps the partition small even for accounts that post constantly. TWCS 1-day windows.
* **Hotspot:** read by every follower's feed request. Cached per author (L1 3 s, L2 60 s) and coalesced, so Cassandra sees
  ~one read per feed instance per 3 s per celebrity.

### feed_by_viewer
* **Query:** a viewer's pushed feed, newest-first, `post_id < cursor`.
* **Key:** `((viewer_id, bucket), post_id DESC)`, `bucket` = 7-day window; reader walks ≤ 5 buckets.
* **Size:** ~60 B/row. Hybrid model: ~247k rows/s average → **173 TB** at 30-day retention × RF (capacity model).
* **TTL:** 30 days (older history comes from pull of authors' timelines). TWCS 7-day windows: whole SSTables expire together,
  so TTL costs no tombstone compaction work.
* **CL:** LOCAL_ONE writes (re-derivable); LOCAL_ONE reads (S14: stayed available with 2 of 3 nodes down).
* **Amplification:** this table *is* the write amplification of push; Hybrid caps it by excluding celebrities.
* **Deletes:** deleted posts are filtered on read and their rows left to expire. Explicit deletes are only issued for
  unfollow/block cleanups where needed.

### fanout_progress
* Coordinator checkpoint per `(post_id, bucket)`: paging state, pages published, completed. TTL 7 days.

### media_by_id, media_processing_steps, moderation_queue, replication_status
* Media status/variants (LCS); processing checkpoints per step (TTL 30 days); moderation queue partitioned by state
  (bounded by reviewer throughput); per-object replication status per target region.
* `moderation_queue` partitioned by state is a hotspot if the pending queue grows very large; production would add a day
  bucket. Documented limit.

### likes_by_post
* **Query:** did U like P (point read); prove like idempotency (LWT insert); recount.
* **Key:** `((post_id, bucket), user_id)`, hash bucket on user spreads a viral post's likes over partitions.
* **CL:** LWT `IF NOT EXISTS` (LOCAL_SERIAL) for like; delete for unlike.

### likes_by_user (ADR-0008)
* **Query:** which posts of this page has viewer V liked? `WHERE user_id=? AND post_bucket=? AND post_id IN (...)`.
* **Key:** `((user_id, post_bucket), post_id)` where `post_bucket` is the 30-day bucket of the *post's* time, so a page of recent
  posts touches 1–2 partitions.
* **Why:** under load, per-post point reads on `likes_by_post` were 20 of the ~60 Cassandra reads per feed page. Replacing them
  with one IN query per bucket cut feed p99 at 500 rps from 106.8 ms to 69.2 ms (PERFORMANCE.md, optimization 1).
* **Consistency:** written after the `likes_by_post` LWT (the source of truth). Retried likes/unlikes re-apply it idempotently,
  even when the LWT reports "already applied", so a failure between the two writes heals on retry.
  **Limitation:** likes made before the table existed were not backfilled.

### comments_by_post
* `((post_id, bucket), comment_id DESC)`, 30-day bucket bounds hot posts.

### notifications_by_user, stories_by_author, conversations_by_user, messages_by_conversation
* Notifications: time-bucketed, TTL 90 days. Stories: native 24 h TTL, TWCS 1-hour windows (no cleanup job). DMs: inbox row per
  conversation (upserted on each message); messages in monthly buckets.

### outbox_events, outbox_checkpoints, outbox_leases
* Cassandra transactional outbox (MESSAGING.md). Partition `(shard, unix minute)`; rows are never deleted (no queue tombstones),
  TTL 7 days, TWCS 6-hour windows. The relay owns a shard via an LWT lease and records a checkpoint `(bucket, last_event_id)`.

### inbox, idempotency_keys, reconciliation_tasks, deletion_jobs
* Inbox dedupe for non-idempotent consumers (TTL 7 days, longer than the max retry horizon); client idempotency keys for POSTs
  (TTL 24 h); repair tasks (TTL 14 days); deletion workflow state.

## Hotspot summary

| Hotspot | Mitigation in this repo | Not implemented |
|---|---|---|
| Celebrity follower list | hash buckets (doubling), paged fan-out | — |
| Celebrity posts read by millions | pull + per-author L1/L2 cache + coalescing | — |
| Viral post likes | hash-bucketed `likes_by_post` | — |
| Viral post counter | — | sharded counters / Redis buffered increments |
| Viral media bytes | CDN with cache lock | — |
| Moderation backlog partition | — | day bucket |

## Repair and anti-entropy

* Production: incremental repair per table on a schedule shorter than `gc_grace_seconds` (default 10 days), run by a repair
  scheduler (e.g. Reaper) one token range at a time. TTL-only TWCS tables (`feed_by_viewer`, `outbox_events`, `stories_by_author`)
  can use `gc_grace_seconds` shorter than the default and are low priority for repair because their data expires.
* Hinted handoff covers short node outages (default window 3 h). S14 ran `nodetool repair -pr` on the restarted node after
  writes made while it was down; it completed.
* Read repair happens on QUORUM reads that see mismatched replicas.

## Self-managed Cassandra vs Amazon Keyspaces

See ADR-0007. Terraform provisions self-managed Cassandra on EC2 (one ASG per AZ, `GossipingPropertyFileSnitch`
with AZ as rack) because the model depends on LWTs, logged batches, counters, TWCS and per-table compaction tuning. Keyspaces
differs on several of these: counters and LWT have restrictions and different cost, and compaction is not user-controlled.

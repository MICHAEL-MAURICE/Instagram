# Posting, fan-out, celebrity handling, feed retrieval and ranking

Code: `src/Workers/Instagram.FanOut.Worker` (write path), `src/Services/Instagram.Feed.Api/FeedService.cs` (read path),
`src/Services/Instagram.Feed.Core` (strategy, classifier, cursor, ranking), `src/Services/Instagram.Ranking.Grpc`.

## Strategies

The strategy is a runtime setting (`PUT /api/feed/admin/config`, stored in Redis hash `config:feed`, cached 2 s per instance),
so the three strategies can be compared on the same data without a redeploy.

| Strategy | Write path | Read path | Write amplification per post | Read cost per page |
|---|---|---|---|---|
| Push (fan-out on write) | every post copied to every follower's `feed_by_viewer` | one partition read (+ Redis ZSET) | followers (50,000 rows for a 50k-follower account) | O(1) partitions |
| Pull (fan-out on read) | none | read up to 1,000 followees' timelines (32 parallel, time budget) and merge | 0 | O(followees) partitions |
| **Hybrid** (default) | push for regular authors; nothing for celebrities | pushed feed + recent posts of followed celebrities (≤ 100, 20 each, cached per author) | followers of regular authors only | O(1) + O(celebrities followed) |

Measured on this stack (`benchmarks/Results/2026-12-12/100328-fanout-comparison-v2.json`; 30 sampled followers per row,
feeds polled every 250 ms from the moment the post was created):

| Strategy | Author | Feed rows written | Fan-out settled | Visible to followers p50 / max | Follower feed read p50 |
|---|---|---|---|---|---|
| Push | celebrity (50,000 logical followers) | 50,000 | 7.8 s | 4.1 s / 4.4 s | 118 ms (during the fan-out burst) |
| Push | regular (713) | 713 | 2.6 s | 2.5 s / 2.7 s | 34 ms |
| Pull | celebrity | 0 | — | 0.2 s / 0.3 s | 78 ms |
| Pull | regular | 0 | — | 0.4 s / 11.1 s\* | 16 ms |
| Hybrid | celebrity | 0 | — | 0.1 s / 0.2 s | 53 ms |
| Hybrid | regular | 713 | 2.6 s | 2.6 s / 2.6 s | 25 ms |

\* One follower had a first page cached in Redis from an earlier poll; the first-page cache (15 s TTL, ±20 % jitter) bounds this staleness.
"Logical followers" include phantom follower rows written by the seeder (see [../performance/PERFORMANCE.md](../performance/PERFORMANCE.md));
fan-out writes a real `feed_by_viewer` row for each of them.

Throughput comparison at 400 rps (Hybrid/Strict/ranking on; same seed; pre-reboot host state):

| Strategy | p50 | p95 | p99 | errors |
|---|---|---|---|---|
| Push | 7.9 ms | 29.2 ms | 47.6 ms | 0 |
| Pull | 20.2 ms | 89.2 ms | 143.5 ms | 0 |
| Hybrid | 8.1 ms | 30.7 ms | 55.0 ms | 0 |

Hybrid reads cost about the same as pure push. Pure pull is 2.6× slower at p99 with only ~50 followees per user; it degrades
linearly with followee count. Pure push writes 50,000 rows for one celebrity post (and would write 100M for a 100M-follower account).

## Regular post (write path)

```mermaid
sequenceDiagram
  autonumber
  participant C as Client
  participant S as social-api
  participant CA as Cassandra
  participant MQ as RabbitMQ
  participant FC as fanout-worker (coordinator)
  participant FB as fanout-worker (batch)
  participant R as Redis
  C->>S: POST /api/posts {mediaIds} Idempotency-Key
  S->>CA: LOGGED BATCH posts_by_id + posts_by_author + outbox_events (LOCAL_QUORUM)
  S-->>C: 201 {postId}
  S->>MQ: outbox relay → post.published
  MQ->>FC: fanout.coordinator
  FC->>CA: author's own feed row (LOCAL_QUORUM)
  FC->>CA: page followers_by_user per bucket (1,000 / page), checkpoint fanout_progress
  FC->>MQ: feed.fanout-requested (one per page)
  MQ->>FB: fanout.batches (8 concurrent per instance)
  FB->>CA: INSERT feed_by_viewer ×1,000 (64 concurrent, LOCAL_ONE, idempotent)
  FB->>R: ZADD into warm viewers' feed ZSETs (pipelined)
```

* A post that references media still processing is stored as `PendingMedia` (`posts_pending_media`) and is published
  when the last media becomes `Ready` (`media.processing-completed` → social-api).
* The coordinator walks every follower bucket (8 in parallel) and checkpoints the paging state per `(post, bucket)` in
  `fanout_progress`. A crashed coordinator resumes from the checkpoint; re-sending a page is harmless because feed rows are
  upserts keyed by `(viewer, bucket, post_id)`.
* Feed rows use LOCAL_ONE: they are re-derivable (a missed row is recovered by the author's timeline in pull/backfill,
  and by read repair), and fan-out is the highest-volume write in the system.
* Follow → `graph.user-followed` → backfill of the followee's 20 most recent posts into the new follower's feed. Unfollow/block
  → the follower's cached feed and first page are invalidated; visibility re-checks hide the posts immediately anyway.

## Celebrity post and classification

```mermaid
sequenceDiagram
  autonumber
  participant S as social-api
  participant MQ as RabbitMQ
  participant FC as fanout-worker
  participant CA as Cassandra
  participant L as feed-api L1 / Redis
  S->>CA: posts_by_id + posts_by_author + celebrity_recent_posts (TTL 14 d) + outbox
  S->>MQ: post.published {authorState: Celebrity}
  MQ->>FC: coordinator
  FC->>CA: author's own feed row only
  FC->>L: invalidate celeb:{author} (next read sees the post)
  Note over FC: no follower fan-out (ig_fanout_skipped_celebrity_total++)
```

**Classifier** (`CelebrityClassifier`, run by `CelebrityClassifierService` on follower-count changes and by a 15 s sweeper):

* Promote at ≥ 10,000 followers, **or** when estimated daily fan-out writes (followers × active ratio × posts/day) exceed
  200,000. Demote below 7,500 followers (hysteresis; no flapping around one threshold).
* Under fan-out pressure (queue lag > 30 s) both thresholds are halved: a lagging system moves more authors to pull.
* **Two-phase transitions** (ADR-0004). `Regular → Promoting → Celebrity` and `Celebrity → Demoting → Regular`, each phase
  lasting at least 90 s. While `Promoting` or `Demoting` an author is **both pushed and pulled**; the reader de-duplicates.
  Every feed-api instance refreshes its in-memory `CelebrityDirectory` within 10 s (or immediately via Redis pub/sub), so by
  the time pushing stops (`Celebrity`) or pulling stops (`Regular`) no reader still relies on the other path.
  Without the intermediate phase a post made during the switch could be in neither path for some readers.
* On `Demoting`, the author's 10 most recent published posts are fanned out (backfill), because followers received no
  pushed rows while the author was a celebrity.

Two transitions were observed during the first seed: the three seeded celebrities were demoted because their state was
written before their follower counters. The seeder was fixed to write counters first (see PERFORMANCE.md).

## Feed retrieval (read path)

```mermaid
flowchart TB
  A[GET /api/feed?cursor&limit] --> B{first page and<br/>feedpage:viewer cached?}
  B -- yes --> W[cached window of candidate ids]
  B -- no --> P1[push candidates:<br/>Redis ZSET feed:viewer, else<br/>Cassandra feed_by_viewer ≤ 5 weekly buckets → warm ZSET]
  B -- no --> P2[pull candidates:<br/>Hybrid: followed celebrities' recent posts, celeb:author L1 3 s / L2 60 s<br/>Pull: every followee's timeline]
  P1 & P2 --> M[merge newest-first, de-duplicate,<br/>cut a chronological window → stable cursor]
  M --> W
  W --> V[visibility, ALWAYS re-evaluated:<br/>post status, author privacy + follow, blocks<br/>Strict: posts at LOCAL_QUORUM; Cached: tiered cache]
  V -->|filtered too much| P1
  V --> RK[rank inside the window<br/>gRPC, 150 ms deadline, breaker 25 failures / 3 s]
  RK -- timeout/breaker open --> CH[chronological order]
  RK --> H[hydrate: counters, viewer's likes likes_by_user, profiles, CDN URLs]
  CH --> H
  H --> OUT[page + nextCursor + diagnostics]
```

* **Cursor stability.** Ranking reorders only within a chronological window; the cursor is the window's oldest post id.
  Scrolling therefore never shows a post twice or skips one, even though the order inside a page is ranked.
* **Visibility is never cached as a decision.** Candidates and post bodies may come from caches, but status, block and privacy
  are evaluated per request. `Strict` reads post rows from Cassandra at LOCAL_QUORUM for every page; `Cached` takes them from
  the tiered cache (event invalidation, staleness bounded by the 5 s L1 TTL if an invalidation is lost) (ADR-0009). S19 measured a
  deleted post disappearing from the feed within 0.01 s in both modes.
* **Bounded work.** At most 100 celebrities merged, 20 posts each; pure pull: at most 1,000 followees with a time budget; up to
  3 extra fill iterations if filtering removed most of a page.
* **Degradation.** Redis down → Cassandra (S11). Ranking down → chronological (S12b; `rankingFallback` in diagnostics).
  Overload → 503 from the 128 + 64 concurrency limiter rather than an unbounded queue (optimization 2 in PERFORMANCE.md).
* **Hot celebrity keys.** `celeb:{author}` is shared by every viewer and served from in-process L1 (3 s), so a celebrity with
  millions of followers costs one Redis read per instance per 3 s, not one per viewer. Concurrent misses are coalesced.

## Ranking

`ranking-grpc` scores the candidates of one window. The default algorithm (`weighted`) is a transparent linear model:

```
score = 1.0 × 2^(−age / halfLife) + 0.8 × affinity(viewer, author) + 0.3 × min(1, ln(1 + likes + k·comments) / 10) + 0.2 × kindPreference
```

* Viewer features (author affinity, kind preference) are kept in Redis hashes (cached in-process 30 s) and updated from
  `engagement.post-liked` / `engagement.comment-created` events (`ranking.features` queue).
* The weights are hand-tuned. **This is not a trained model**, and nothing here claims relevance quality; the point is the
  integration contract (deadline, fallback, window-preserving cursor). A learned model (e.g. a GBDT over the same features)
  replaces `IRankingAlgorithm` without changing the feed service.
* `chronological` is selectable as an algorithm and is the automatic fallback.

Measured cost (500 rps, pre-reboot): ranking on p50 11.8 / p99 120.8 ms; ranking off p50 7.9 / p99 72.3 ms. On this
single host the ranking service competes for the same 4 cores, so part of the difference is CPU contention, not network.

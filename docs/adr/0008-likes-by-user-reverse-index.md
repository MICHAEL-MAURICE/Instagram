# ADR-0008: `likes_by_user` reverse index

**Status:** Accepted (measured)

## Context
Every feed page shows "liked by you" for ~20 posts. With only `likes_by_post`, that is one point read per post (20 of ~60
Cassandra reads per page in Strict mode), found by per-statement latency metrics during the first load test.

## Decision
Add `likes_by_user ((user_id, post_bucket), post_id)`, where `post_bucket` is the 30-day bucket of the post's time. One `IN` query per
bucket answers the whole page (usually 1–2 partitions). `likes_by_post` remains the source of truth (LWT); the reverse index is written
after it and re-applied on retries even when the LWT reports "not applied", so a crash between the two writes heals on retry.

## Evidence
500 rps feed (Hybrid, Strict, ranking on): p50 16.2 → 11.0 ms, p95 68.9 → 41.4 ms, p99 106.8 → 69.2 ms
(`005612-opt1-before-likes-index-500rps.json`, `005835-opt1-after-likes-index-500rps-warm.json`).

## Consequences
One extra write per like/unlike; partitions bounded by the likes a user gives to one 30-day window of posts.
Likes made before the table existed were **not backfilled** (a one-off job reading `likes_by_post` would do it).

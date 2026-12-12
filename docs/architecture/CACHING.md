# Caching

Code: `src/BuildingBlocks/Instagram.BuildingBlocks/Caching` (`TieredCache`, `SingleFlight`, `RedisCircuit`),
`src/Services/Instagram.Social.Data/FeedCache.cs` (feed ZSETs, first-page cache).

## Layers

| Layer | What | Where |
|---|---|---|
| Client / browser | immutable media (1 year), web assets (7 days) | `Cache-Control` from CDN / web nginx |
| CDN | media bytes; cache lock; stale-on-error | nginx (local), CloudFront (production) |
| L1 (in-process) | bounded `IMemoryCache` (100k entries) per instance: hot profiles, posts, celebrity recent-post lists | every API/worker |
| L2 (Redis) | shared cache-aside entries; per-viewer feed ZSETs (500 entries, 48 h); first-page cache (15 s); runtime config; pub/sub | Redis (ElastiCache cluster mode in production) |
| Source of truth | Cassandra / PostgreSQL / object storage | — |

## Policies

| Cache key | L1 TTL | L2 TTL | Negative TTL | Invalidation |
|---|---|---|---|---|
| `profile:{id}` | 30 s | 10 min | 10 s | TTL only: no explicit invalidation, so an edited name/avatar can be stale in hydrated feeds for up to the L2 TTL (10 min). Documented limitation. |
| `postcounts:{id}` (likes/comments) | 2 s | 5 s | — | TTL only (display data) |
| `following:{viewer}` | 10 s | 5 min | — | follow/unfollow event |
| `celeb:{author}` (recent post ids) | 3 s | 60 s | — | new celebrity post, post deletion |
| `post:{id}` | 5 s | 10 min | 5 s | post deletion / moderation |
| `features:{viewer}` (ranking features, ranking-grpc) | 30 s | none (L1 only; features live in Redis hashes) | — | TTL |
| `feed:{viewer}` ZSET | — | 48 h, 500 newest | — | fan-out ZADD; unfollow/block → delete |
| `feedpage:{viewer}` | — | 15 s ± 20 % | — | unfollow/block → delete |

All TTLs get ±20 % jitter so keys written together do not expire together.

## Mechanisms

* **Cache-aside with request coalescing.** `SingleFlight` makes concurrent misses for one key share a single factory call.
  When a hot key expires, one request per instance reaches the database, not thousands (`ig_cache_coalesced_total`).
* **Hot keys.** L1 absorbs them. The celebrity recent-post list is read by every follower's feed request, but each feed
  instance reads it from Redis at most once per 3 s.
* **Negative caching.** Not-found profiles/posts are cached briefly (10 s / 5 s), so scans for nonexistent ids don't reach Cassandra.
* **Invalidation.** Writers delete the L2 key and publish the key on a Redis channel; every instance drops its L1 copy.
  Pub/sub is best effort, so the short L1 TTL bounds staleness when a message is lost.
* **Redis circuit breaker.** 3 consecutive failures open the circuit for 5 s. While it is open, callers skip Redis immediately
  and go to L1 + Cassandra; a half-open probe closes it. Redis command timeouts are **250 ms** (sync and async). Redis normally
  answers in about 1 ms, and a longer timeout makes every request hold a feed-limiter permit while a hung Redis is detected
  (ADR-0010). Timeouts, Redis exceptions, disposal and multiplexer-originated cancellation all count as failures and return the
  fallback.
* **S11 history** (Redis `docker pause`d, 200 rps feed):
  * Epoch A, 1 s timeouts, 512 + 256 limiter: 0 errors. p99 84 → 1,983 ms; server time 9.5 → 91.8 ms.
  * Final run 1, 1 s timeouts, 128 + 64 limiter: **failed**, 2.27 % 503s (limiter saturated while requests waited on Redis).
  * Final run 2, 250 ms timeouts: passed its < 1 % threshold, but with 0.83 % **500s** from an uncaught `TaskCanceledException`.
  * Final run 3, with cancellation caught: one run had 0 errors. The next had 0.72 % 500s, this time from
    `InvalidOperationException` ("Reading is not allowed after reader was completed") raised by the multiplexer's pipe reader
    during connection teardown.
  * Fix: a cache operation's failure must never fail the request, so `RedisCircuit.TryAsync` (and the two direct Redis call
    sites) now fall back on any non-fatal exception. After this fix, 3 runs had no 500s. Errors were 0 %, 0.65 % and 0.77 %, all 503
    load shedding, with p99 0.10 / 0.99 / 1.08 s during the outage. The circuit opened once per run and stayed open until Redis
    returned, so the remaining 503s are not repeated Redis timeouts. They most likely come from the limiter shedding while every
    feed read hits Cassandra with no cache on this CPU-bound host. That was not isolated: the scenario records no per-second
    timeline. ([TEST-RESULTS.md](../testing/TEST-RESULTS.md))

  Likes kept working throughout, and new posts became visible without Redis in 3.9–6.2 s. A paused Redis hangs connections
  instead of refusing them, which is the worst case for a timeout-based breaker.
* **Feed ZSETs only for active viewers.** A ZSET is created when a viewer reads their feed (warmed from Cassandra) and
  receives fan-out ZADDs afterwards (only if it exists). Inactive users cost no Redis memory. A `__complete` sentinel records that
  the ZSET holds the full recent window, so a partial ZSET is never mistaken for an empty feed.
* **Security rule:** cached candidates and cached post bodies never decide visibility. Status, block and privacy are evaluated per
  request after the cache (FEED.md).

## Redis configuration

Local: `maxmemory 1gb`, `allkeys-lru`, persistence off (`appendonly no`, `save ""`). Redis is a cache here; all of it can
be rebuilt from Cassandra, which is exactly what happens after the restarts measured in S11 and in the cold-cache benchmark.
Production: ElastiCache cluster mode with shards across AZs and one replica per shard (Terraform `modules/region/data.tf`);
capacity model ≈ 3.7 TB of cached feed and object data.

## Measured effect

* Cold vs warm (300 rps, after flushing Redis and restarting feed-api and social-api): cold p50 13.0 ms / p99 3,211 ms with 2.15 %
  503s while caches and JIT warmed up; warm p50 8.3 ms / p99 75.3 ms with 0 errors (`015132-cold-cache-300rps.json`,
  `015254-warm-cache-300rps.json`). The cold-start tail is the reason feed-api warms its ranking connection and the reason
  the limiter rejects early instead of queueing.
* Cassandra-only vs Redis-cached post reads (the `Strict` vs `Cached` visibility modes, 500 rps): Strict p50 11.8 / p99 68.1 ms;
  Cached p50 5.8 / p99 96.3 ms on the first run. The Cached ramp met the SLO at every step up to 1,250 rps (p99 100.5 ms), the
  highest rate tried pre-reboot. See PERFORMANCE.md for the full table and caveats.

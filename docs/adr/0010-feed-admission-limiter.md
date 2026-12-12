# ADR-0010: Small feed-api concurrency limiter

**Status:** Accepted (measured)

## Context
Under overload, a deep admission queue (512 permits + 256 queued) let admitted requests wait seconds, so p99 of *successful*
requests went to 2.4–2.9 s. Goodput did not improve.

## Decision
128 permits + 64 queued (configurable: `Feed__MaxConcurrentRequests`, `Feed__MaxQueuedRequests`); reject with 503 beyond that.
Little's law: 1,000 rps × ~10–50 ms service time needs only 10–50 concurrent requests, so 128 permits leave headroom.

## Evidence (same host state for all three)
| Limiter | spike 200→1500→200 p99 | spike goodput | 2,000 rps overload p99 | overload goodput |
|---|---|---|---|---|
| 512 + 256 | 2.43 s | 272 rps | 2.89 s | 561 rps |
| 128 + 64 | 0.51 s | 293 rps | 0.72 s | 573 rps |
| 64 + 0 | 0.24 s | 261 rps | 0.30 s | 546 rps |

## Consequences
Lower tail latency for admitted requests and slightly better goodput. Goodput under 2× overload remains well below the
sustainable rate on this single host (rejections still cost gateway and feed-api CPU). The next step is admission control at the
gateway (adaptive concurrency based on observed latency), so that rejected requests cost almost nothing. Not implemented.

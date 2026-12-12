# ADR-0010: Smaller feed-api concurrency limiter

**Status:** Accepted (measured; a trade-off, not a free win)

## Context
Under overload, a deep admission queue (512 permits + 256 queued) let admitted requests wait seconds. The p99 of *successful*
requests went to 2.4–2.9 s, and goodput did not improve.

## Decision
Use 128 permits + 64 queued, and reject with 503 beyond that. Both are configurable (`Feed__MaxConcurrentRequests`,
`Feed__MaxQueuedRequests`, compose variables `FEED_MAX_CONCURRENT` / `FEED_MAX_QUEUED`).

Little's law: 1,000 rps × ~10–50 ms service time needs only 10–50 requests in flight, so 128 permits leave headroom when the host
is healthy.

## Evidence (epoch B, same seed, one host; raw files in `benchmarks/Results/2026-12-12/`)
Overload and spike:

| Limiter | spike 200→1500→200 p99 | spike goodput | 2,000 rps overload p99 | overload goodput |
|---|---|---|---|---|
| 512 + 256 | 2.43 s | 272 rps | 2.89 s | 561 rps |
| 256 + 128 | 0.96 s | 285 rps | 1.24 s | 593 rps |
| 128 + 64 | 0.51 s | 293 rps | 0.72 s | 573 rps |
| 64 + 0 | 0.24 s | 261 rps | 0.30 s | 546 rps |

Ramp, SLO p99 ≤ 500 ms and errors ≤ 1 %, 30 s steps:

| Limiter | 500 rps | 600 rps | 750 rps | Max sustainable |
|---|---|---|---|---|
| 512 + 256 | p99 229 ms, 0 % | p99 279 ms, 0 % | p99 1.68 s, 8.8 % 503 | **600 rps** |
| 256 + 128 | p99 208 ms, 0 % | p99 506 ms, 0 % | p99 838 ms, 3.3 % 503 | 500 rps |
| 128 + 64 | p99 193 ms, 0 % | p99 524 ms, 1.4 % 503 | p99 439 ms, 4.1 % 503 (goodput 719) | 500 rps |

## Consequences
* A tight limiter bounds the latency of admitted requests under overload: 0.7 s instead of 2.9 s at 2,000 rps.
* The price is that it sheds earlier. Near the knee (600 rps on this host) it rejects about 1 % of requests that the deep queue
  would have served within the SLO. On this host, the "max sustainable throughput" result is 500 rps with 128+64 and 600 rps with
  512+256.
* 128 + 64 is kept as the default because predictable tail latency under spikes matters more for a feed than serving the last
  ~15 % of a saturated host. Run-to-run variance at the knee on this shared 4-vCPU host is of the same order as the difference,
  so the two ramps differ by at most one step.
* Goodput under 2× overload stays below the sustainable rate whatever the limiter, because rejections still cost gateway and
  feed-api CPU. The next step is adaptive admission at the gateway, driven by observed latency, so that rejected requests cost
  almost nothing. Not implemented.

# ADR-0003: Hybrid feed (push for regular authors, pull for celebrities)

**Status:** Accepted

## Context
Pure push writes one row per follower per post: 174M rows/s in the capacity model, driven by celebrities. Pure pull reads every
followee's timeline per request: slow and expensive for users following hundreds of accounts.

## Decision
Push for regular authors, pull (merge-on-read from `celebrity_recent_posts`, cached per author) for celebrities. The strategy
is a runtime switch (Push / Pull / Hybrid) so all three can be measured on the same data.

## Evidence (this repo)
* Write: a 50,000-follower post writes 50,000 rows under Push, 0 under Hybrid (`100328-fanout-comparison-v2.json`).
* Visibility: celebrity post visible to followers in 0.1–0.2 s (Hybrid) vs 4.1 s p50 (Push, behind the 50k-row fan-out).
* Read at 400 rps: Hybrid p99 55 ms ≈ Push 48 ms; Pull 143 ms.
* Theoretical: ≈ 700× fewer feed rows/s than pure push (CAPACITY-MODEL.md).

## Consequences
Two read paths to merge and de-duplicate; a classifier to decide who is a celebrity (ADR-0004); hot celebrity keys need L1
caching and request coalescing.

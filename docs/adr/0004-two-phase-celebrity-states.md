# ADR-0004: Two-phase celebrity transitions

**Status:** Accepted

## Context
An author's serving mode flips between push and pull as followers grow or shrink. Writers (fan-out workers) and readers
(every feed-api instance, with an in-memory celebrity directory) learn about the change at different times. With a single
flip, a post published during the switch can be in *neither* path for some readers: the fan-out already skipped it, and a reader
with a stale directory doesn't pull it yet.

## Decision
States `Regular → Promoting → Celebrity → Demoting → Regular`.
* `Promoting` and `Demoting`: the author is **both pushed and pulled**; the reader de-duplicates by post id.
* Each intermediate phase lasts at least 90 s, longer than the directory refresh (10 s, plus pub/sub), so every reader has
  switched before the old path is turned off.
* Hysteresis: promote at ≥ 10,000 followers (or a daily fan-out write budget of 200,000), demote below 7,500. Thresholds halve under fan-out queue pressure.
* On `Demoting`, the author's 10 most recent posts are fanned out (followers got no pushed rows while the author was a celebrity).

## Consequences
* Transitions are safe without distributed locks or a synchronous broadcast.
* Duplicate work during the 90 s window (both paths), which is cheap.
* Observed: a seeding-order bug once demoted the seeded celebrities (state written before counters). The classifier did what it
  was told; the seeder was fixed (PERFORMANCE.md).

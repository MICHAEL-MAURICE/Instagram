# ADR-0002: Follower bucket doubling

**Status:** Accepted

## Context
`followers_by_user` partitioned only by `user_id` makes a celebrity's partition hold 100M+ rows: unbounded size, slow compaction
and repair, and a single replica set serving the whole fan-out read.

## Decision
Partition key `(user_id, bucket)` with `bucket = hash(follower_id) mod B`. `B = users_by_id.follower_buckets` is a power of two,
`next_pow2(ceil(followers / 50,000))`, capped at 4,096, and **it only grows** (doubling). The bucket used for a follow is stored
in `following_by_user.follower_bucket`.

## Why doubling works without migration
For any `h`, `h mod B_old` < `B_old` ≤ `B_new`, so every historical row is in a bucket in `0..B_new-1`. Readers always enumerate
all current buckets; rows written under an old B are simply found in a lower bucket. No row is rewritten when B changes.
Buckets are uneven after growth (old buckets hold rows from several eras), but each is still bounded by roughly the target
size at the time it was the active range.

## Consequences
* Fan-out reads B partitions (in parallel, 8 at a time) with paging; a 100M-follower account has 4,096 buckets of ~24k rows.
* Unfollow deletes the exact row through the stored bucket, so no rehashing and no scatter-delete.
* Small accounts (B=1) pay nothing.
* B never shrinks after unfollows, which wastes nothing but some empty partitions.

-- =====================================================================================
-- Instagram-like social data model for Apache Cassandra (query-first design).
-- Every table answers one access pattern with a single-partition (or bounded multi-partition)
-- read. No ALLOW FILTERING, no secondary indexes on request paths.
-- {{REPLICATION}} is substituted by the schema migrator:
--   local single node : {'class':'NetworkTopologyStrategy','datacenter1':1}
--   local 3-node      : {'class':'NetworkTopologyStrategy','datacenter1':3}
--   production        : {'class':'NetworkTopologyStrategy','us-east':3,'eu-west':3}
-- Full rationale per table: docs/architecture/cassandra-data-model.md
-- =====================================================================================

CREATE KEYSPACE IF NOT EXISTS instagram WITH replication = {{REPLICATION}} AND durable_writes = true;

-- ---------------------------------------------------------------- profiles
-- Q: get profile by id. Writes: rare. CL: LOCAL_QUORUM.
CREATE TABLE IF NOT EXISTS instagram.users_by_id (
    user_id uuid PRIMARY KEY,
    username text,
    display_name text,
    bio text,
    avatar_media_id uuid,
    is_private boolean,
    celebrity_state text,        -- Regular | Promoting | Celebrity | Demoting (see ADR-0004)
    celebrity_state_since timestamp,
    follower_buckets int,        -- current hash-bucket count for followers_by_user (only ever doubles)
    created_at timestamp,
    updated_at timestamp
) WITH compaction = {'class':'LeveledCompactionStrategy'};

-- Q: resolve username -> user id. Uniqueness is enforced in PostgreSQL (identity service).
CREATE TABLE IF NOT EXISTS instagram.users_by_username (
    username text PRIMARY KEY,
    user_id uuid
) WITH compaction = {'class':'LeveledCompactionStrategy'};

-- Counters cannot share a table with regular columns. Approximate under retries; reconciled
-- by the maintenance worker (recount from followers partitions / posts_by_author).
CREATE TABLE IF NOT EXISTS instagram.user_counters (
    user_id uuid PRIMARY KEY,
    followers counter,
    following counter,
    posts counter
);

-- ---------------------------------------------------------------- social graph
-- Q: page through the followers of X (fan-out, follower list).
-- Partition = (user, bucket). bucket = hash(follower_id) mod B where B = follower_buckets(user) at
-- follow time. B only doubles (1,2,4..4096) as the account grows, so every historical bucket is
-- < current B and readers simply enumerate 0..B-1; the bucket used is stored on the following row
-- so unfollow deletes the exact row. Target <= ~50k rows (~4 MB) per partition.
CREATE TABLE IF NOT EXISTS instagram.followers_by_user (
    user_id uuid,
    bucket int,
    follower_id uuid,
    followed_at timestamp,
    PRIMARY KEY ((user_id, bucket), follower_id)
) WITH compaction = {'class':'LeveledCompactionStrategy'};

-- Q: who does X follow (feed pull/merge, privacy checks, "does viewer follow author").
-- Bounded by the product follow limit (7,500), so one partition per user is safe.
CREATE TABLE IF NOT EXISTS instagram.following_by_user (
    user_id uuid,
    followee_id uuid,
    follower_bucket int,         -- bucket of the mirror row in followers_by_user
    followed_at timestamp,
    PRIMARY KEY (user_id, followee_id)
) WITH compaction = {'class':'LeveledCompactionStrategy'};

-- Q: which accounts are currently served by pull (merge-on-read)? Loaded into memory by every
-- feed instance (celebrities are a tiny fraction of users). 16 hash buckets keep partitions small.
CREATE TABLE IF NOT EXISTS instagram.celebrity_accounts (
    bucket int,
    user_id uuid,
    state text,
    since timestamp,
    PRIMARY KEY (bucket, user_id)
);

-- Q: pending follow requests for a private account.
CREATE TABLE IF NOT EXISTS instagram.follow_requests_by_target (
    target_id uuid,
    requester_id uuid,
    requested_at timestamp,
    PRIMARY KEY (target_id, requester_id)
);

-- Q: is there a block between viewer and X (either direction)? Both directions are written
-- (logged batch) so the check is one partition read of the viewer.
CREATE TABLE IF NOT EXISTS instagram.blocks_by_user (
    user_id uuid,
    other_id uuid,
    direction text,              -- 'blocked' (user blocked other) | 'blocked_by' (other blocked user)
    created_at timestamp,
    PRIMARY KEY (user_id, other_id)
);

-- ---------------------------------------------------------------- posts
-- Q: hydrate a post by id (feed hydration, deep links). Single-row partition.
CREATE TABLE IF NOT EXISTS instagram.posts_by_id (
    post_id timeuuid PRIMARY KEY,
    author_id uuid,
    caption text,
    media_ids list<uuid>,
    media_json text,             -- denormalised variant manifest (keys, sizes) for zero-join hydration
    status text,                 -- PendingMedia | Published | Deleted | Moderated
    author_private boolean,
    created_at timestamp,
    updated_at timestamp
) WITH compaction = {'class':'LeveledCompactionStrategy'};

-- Q: posts waiting for a media item to finish processing (published when all media are Ready).
CREATE TABLE IF NOT EXISTS instagram.posts_pending_media (
    media_id uuid,
    post_id timeuuid,
    PRIMARY KEY (media_id, post_id)
) WITH default_time_to_live = 604800;

-- Q: a user's posts newest-first (profile grid, pull model, celebrity merge, backfill).
-- Time bucket = 30-day window (unix_days / 30) bounds partition growth for prolific authors.
CREATE TABLE IF NOT EXISTS instagram.posts_by_author (
    author_id uuid,
    bucket int,
    post_id timeuuid,
    status text,
    PRIMARY KEY ((author_id, bucket), post_id)
) WITH CLUSTERING ORDER BY (post_id DESC)
  AND compaction = {'class':'TimeWindowCompactionStrategy','compaction_window_unit':'DAYS','compaction_window_size':30};

-- Q: recent posts of a celebrity for merge-on-read. Bounded read (LIMIT n), 14-day TTL keeps
-- the partition small even for accounts that post constantly. Hot partition -> cached in Redis + L1.
CREATE TABLE IF NOT EXISTS instagram.celebrity_recent_posts (
    author_id uuid,
    post_id timeuuid,
    PRIMARY KEY (author_id, post_id)
) WITH CLUSTERING ORDER BY (post_id DESC)
  AND default_time_to_live = 1209600
  AND compaction = {'class':'TimeWindowCompactionStrategy','compaction_window_unit':'DAYS','compaction_window_size':1};

-- Q: a viewer's precomputed (pushed) feed, newest-first, paged by post_id < cursor.
-- Bucket = 7-day window; 30-day TTL bounds storage (older history comes from pull).
CREATE TABLE IF NOT EXISTS instagram.feed_by_viewer (
    viewer_id uuid,
    bucket int,
    post_id timeuuid,
    author_id uuid,
    PRIMARY KEY ((viewer_id, bucket), post_id)
) WITH CLUSTERING ORDER BY (post_id DESC)
  AND default_time_to_live = 2592000
  AND compaction = {'class':'TimeWindowCompactionStrategy','compaction_window_unit':'DAYS','compaction_window_size':7};

-- Fan-out checkpoint: coordinator progress per post so a crashed worker resumes where it stopped.
CREATE TABLE IF NOT EXISTS instagram.fanout_progress (
    post_id timeuuid,
    bucket int,
    paging_state blob,
    pages_published int,
    followers_enqueued bigint,
    completed boolean,
    updated_at timestamp,
    PRIMARY KEY (post_id, bucket)
) WITH default_time_to_live = 604800;

-- ---------------------------------------------------------------- media
-- Q: media status + variants by id. Written by the media worker.
CREATE TABLE IF NOT EXISTS instagram.media_by_id (
    media_id uuid PRIMARY KEY,
    owner_id uuid,
    kind text,
    status text,                 -- Uploaded | Queued | Processing | Ready | Failed | Flagged | Deleted
    progress int,
    content_type text,
    size_bytes bigint,
    sha256 text,
    width int,
    height int,
    duration_ms int,
    variants_json text,
    moderation_state text,       -- NotReviewed | Approved | PendingReview | Rejected
    moderation_reason text,
    failure_reason text,
    attempts int,
    created_at timestamp,
    updated_at timestamp
) WITH compaction = {'class':'LeveledCompactionStrategy'};

-- Processing checkpoints: which deterministic derivative steps already completed (crash recovery).
CREATE TABLE IF NOT EXISTS instagram.media_processing_steps (
    media_id uuid,
    step text,
    object_key text,
    completed_at timestamp,
    PRIMARY KEY (media_id, step)
) WITH default_time_to_live = 2592000;

-- Q: moderation review queue by state.
CREATE TABLE IF NOT EXISTS instagram.moderation_queue (
    state text,
    media_id uuid,
    owner_id uuid,
    reason text,
    score double,
    created_at timestamp,
    PRIMARY KEY (state, media_id)
);

-- Replication tracking per object and target region.
CREATE TABLE IF NOT EXISTS instagram.replication_status (
    media_id uuid,
    object_key text,
    target_region text,
    status text,
    attempts int,
    updated_at timestamp,
    PRIMARY KEY (media_id, object_key, target_region)
);

-- ---------------------------------------------------------------- engagement
-- Q: did user U like post P (point read); like rows also prove idempotency (LWT insert).
-- Hash bucket on user spreads a viral post's likes over many partitions.
CREATE TABLE IF NOT EXISTS instagram.likes_by_post (
    post_id timeuuid,
    bucket int,
    user_id uuid,
    liked_at timestamp,
    PRIMARY KEY ((post_id, bucket), user_id)
);

-- Q: which posts of this feed page has viewer V liked?  SELECT post_id ... WHERE user_id=? AND post_bucket=? AND post_id IN ?
-- Reverse index of likes_by_post (added after load testing: the per-post point reads were 20 of the ~60
-- Cassandra reads per feed page). Partition = (viewer, 30-day bucket of the POST's time), so a page of
-- recent posts touches 1-2 partitions. Size bound: likes a user gives to posts from one 30-day window.
-- Written after the likes_by_post LWT (the source of truth); a retried like/unlike re-applies it idempotently.
CREATE TABLE IF NOT EXISTS instagram.likes_by_user (
    user_id uuid,
    post_bucket int,
    post_id timeuuid,
    liked_at timestamp,
    PRIMARY KEY ((user_id, post_bucket), post_id)
) WITH compaction = {'class':'LeveledCompactionStrategy'};

-- Q: like/comment counts for a page of posts (SELECT ... WHERE post_id IN ?). Counter table: increments are
--    not idempotent, so a failed increment after a successful like row is repaired from likes_by_post
--    (reconciliation_tasks "post-counter-recount").
CREATE TABLE IF NOT EXISTS instagram.post_counters (
    post_id timeuuid PRIMARY KEY,
    likes counter,
    comments counter
);

-- Q: newest comments of a post, paged. 30-day bucket bounds hot posts.
CREATE TABLE IF NOT EXISTS instagram.comments_by_post (
    post_id timeuuid,
    bucket int,
    comment_id timeuuid,
    author_id uuid,
    author_username text,
    body text,
    status text,
    PRIMARY KEY ((post_id, bucket), comment_id)
) WITH CLUSTERING ORDER BY (comment_id DESC);

-- ---------------------------------------------------------------- notifications
CREATE TABLE IF NOT EXISTS instagram.notifications_by_user (
    user_id uuid,
    bucket int,
    notification_id timeuuid,
    kind text,
    actor_id uuid,
    subject_id uuid,
    body text,
    PRIMARY KEY ((user_id, bucket), notification_id)
) WITH CLUSTERING ORDER BY (notification_id DESC)
  AND default_time_to_live = 7776000;

-- ---------------------------------------------------------------- stories (extension)
-- Native 24h TTL: stories disappear without a cleanup job.
CREATE TABLE IF NOT EXISTS instagram.stories_by_author (
    author_id uuid,
    story_id timeuuid,
    media_id uuid,
    media_json text,
    created_at timestamp,
    PRIMARY KEY (author_id, story_id)
) WITH CLUSTERING ORDER BY (story_id DESC)
  AND default_time_to_live = 86400
  AND compaction = {'class':'TimeWindowCompactionStrategy','compaction_window_unit':'HOURS','compaction_window_size':1};

-- ---------------------------------------------------------------- direct messages (extension)
-- Q: inbox list for a user (SELECT ... WHERE user_id = ?). One row per conversation, upserted on each message.
CREATE TABLE IF NOT EXISTS instagram.conversations_by_user (
    user_id uuid,
    conversation_id uuid,
    other_user_id uuid,
    last_message_at timestamp,
    last_preview text,
    PRIMARY KEY (user_id, conversation_id)
);

-- Q: newest messages of a conversation, paged (WHERE conversation_id = ? AND bucket = ? AND message_id < ?).
--    Monthly buckets bound partition size for long-lived conversations.
CREATE TABLE IF NOT EXISTS instagram.messages_by_conversation (
    conversation_id uuid,
    bucket int,
    message_id timeuuid,
    sender_id uuid,
    body text,
    PRIMARY KEY ((conversation_id, bucket), message_id)
) WITH CLUSTERING ORDER BY (message_id DESC);

-- ---------------------------------------------------------------- reliability infrastructure
-- Transactional outbox for Cassandra writers. Business rows + outbox row are written in one
-- LOGGED batch (atomic: all mutations eventually apply). Partition = (shard, minute bucket);
-- rows are never deleted (no queue tombstones) and expire via TTL; relays track a checkpoint.
CREATE TABLE IF NOT EXISTS instagram.outbox_events (
    shard int,
    bucket bigint,               -- unix minute
    event_id timeuuid,
    event_type text,
    envelope text,
    PRIMARY KEY ((shard, bucket), event_id)
) WITH CLUSTERING ORDER BY (event_id ASC)
  AND default_time_to_live = 604800
  AND compaction = {'class':'TimeWindowCompactionStrategy','compaction_window_unit':'HOURS','compaction_window_size':6};

-- Q: relay resume point per shard (WHERE relay = ? AND shard = ?).
CREATE TABLE IF NOT EXISTS instagram.outbox_checkpoints (
    relay text,
    shard int,
    bucket bigint,
    last_event_id timeuuid,
    PRIMARY KEY (relay, shard)
);

-- Lease per outbox shard (LWT) so one relay instance owns a shard at a time.
CREATE TABLE IF NOT EXISTS instagram.outbox_leases (
    relay text,
    shard int,
    owner text,
    PRIMARY KEY (relay, shard)
);

-- Durable inbox for non-idempotent side effects (counters, notifications).
CREATE TABLE IF NOT EXISTS instagram.inbox (
    consumer text,
    message_id uuid,
    processed_at timestamp,
    PRIMARY KEY ((consumer, message_id))
) WITH default_time_to_live = 604800;

-- Idempotency keys for client retries of non-idempotent POSTs (create post, comment, message).
CREATE TABLE IF NOT EXISTS instagram.idempotency_keys (
    scope text,
    key text,
    result_id uuid,
    created_at timestamp,
    PRIMARY KEY ((scope, key))
) WITH default_time_to_live = 86400;

-- Repair tasks recorded when a multi-step denormalised write partially fails (e.g. like row
-- written, counter increment failed). The maintenance worker replays them.
CREATE TABLE IF NOT EXISTS instagram.reconciliation_tasks (
    kind text,
    task_id timeuuid,
    target_id uuid,
    payload text,
    attempts int,
    PRIMARY KEY (kind, task_id)
) WITH default_time_to_live = 1209600;

-- Distributed deletion workflow state.
CREATE TABLE IF NOT EXISTS instagram.deletion_jobs (
    job_id uuid PRIMARY KEY,
    kind text,
    target_id uuid,
    owner_id uuid,
    status text,
    steps_done set<text>,
    created_at timestamp,
    updated_at timestamp
);

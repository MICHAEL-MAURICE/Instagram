# Object storage and CDN

## Buckets and keys

| Bucket | Contents | Public? | Lifecycle (production, Terraform `modules/region/storage.tf`) |
|---|---|---|---|
| `ig-uploads-temp` | `sessions/{sessionId}/chunks/{n}-{hash16}` upload chunks | no | expire after 2 days (backstop for the upload sweeper) |
| `ig-media-quarantine` | `originals/{mediaId}`: assembled, unscanned originals | no, never served | STANDARD_IA after 30 days, DEEP_ARCHIVE after 180 days. Originals are kept so variants can be regenerated with new codecs. |
| `ig-media` | `m/{shard}/{mediaId}/{variant}.{ext}` and HLS trees | through the CDN only (CloudFront OAC in production) | INTELLIGENT_TIERING after 30 days, GLACIER_IR after 365 days, noncurrent versions expire after 30 days |

* `shard` is the last two hex characters of the media id. S3 scales request rate per key prefix, so 256 prefixes
  spread a viral upload burst.
* Keys are a pure function of `(mediaId, variant)` and content for a key never changes. That is what makes
  `Cache-Control: public, max-age=31536000, immutable` safe, and what makes reprocessing idempotent.
* Buckets are KMS-encrypted, block all public access, and are versioned (media). Cross-region replication (S3 CRR with
  Replication Time Control, 15-minute SLA) copies the `m/` prefix of `ig-media` to the secondary region as STANDARD_IA
  (`infrastructure/terraform/main.tf`). **Quarantine originals are not replicated** in the Terraform: losing the primary region
  loses the ability to regenerate variants from originals (the variants themselves survive). Adding a second CRR rule closes this gap.
* Locally, RustFS provides the S3 API (ADR-0006). **RustFS does not execute lifecycle transitions**; the lifecycle rules
  above exist only in Terraform and were validated, not applied.

## CDN

Locally the CDN is nginx (`infrastructure/nginx/cdn.conf.template`). In production it is CloudFront
(`infrastructure/terraform/modules/cdn`) with an origin group (primary bucket → replica bucket on 5xx/403/404),
Origin Shield, an immutable cache policy, and a trusted key group for private paths.

| Path | Behaviour |
|---|---|
| `/m/<key>` (public media) | Cache key = path only (no cookies, query string or auth header forwarded). 30-day cache; `proxy_cache_lock` coalesces concurrent misses for one object into one origin fetch. Stale content is served on origin errors (`proxy_cache_use_stale`). Origin failover to the replica endpoint (`backup` upstream, `proxy_next_upstream` on errors/5xx/404). Responses carry `X-Cache-Status`. |
| `/p/<key>?md5=..&expires=..` (private media) | nginx `secure_link`: md5 over `expires + uri + secret`, base64url. Invalid → 403, expired → 410. Separate cache namespace (`private$uri`), `Cache-Control: private, max-age=300`. The CloudFront equivalent is signed URLs/cookies with a key group. |

### Which URL a viewer gets

The social service decides per post at hydration time: posts of public accounts get `/m/` URLs; posts of
private accounts get `/p/` URLs signed for a short lifetime, and only for viewers who pass the follow check.

**Known limitation (measured, S19):** a `/m/` URL issued while an account was public keeps working after the
account goes private, until the CDN entry is purged. New feed/profile responses stop issuing it immediately
(visibility is re-evaluated per request). Closing this gap fully means re-keying or purging the account's media on a
privacy change. That is a CDN invalidation per object and is not implemented.

### Measured behaviour

* S16 (old media made popular again): a burst of 50 concurrent requests on an uncached key → 1 origin fetch (MISS, 5.4 ms) and
  49 HITs (cache lock). HIT p50 afterwards 0.23 ms.
* S15 (object storage stopped): a cached object is still served (`200 HIT`). An uncached object fails within the 2 s connect
  timeout (`504`, no hang). The feed keeps working (`200`) because it never touches object storage. Upload initiation still succeeds
  (`201`, session state is in PostgreSQL). The origin served again 9.3 s after restart. The replica origin was **not** running in
  that experiment, so failover to the replica was not exercised end to end; it exists only as configuration (nginx `backup`
  upstream, CloudFront origin group).

## Deletion and purge

Deletion is a workflow in maintenance-worker (`DeletionHandlers.cs`), tracked in `deletion_jobs` with one idempotent
step per stage: `mark-deleted → delete-primary → delete-replica → delete-original → purge-cdn`. A step is recorded only after
it succeeds, so a crash resumes at the first unfinished step. See the deletion sequence in [../diagrams/DIAGRAMS.md](../diagrams/DIAGRAMS.md).
S17 measured it end to end. Before the delete, all three variants were CDN HITs. After `DELETE /api/posts/{id}`, the post was hidden from
feed and API immediately. The deletion job completed all five steps; the origin returned 404 for the deleted object; and every
variant was gone from the CDN 2.29 s after the delete (2.3 s to full cleanup). S19 also measured a deleted post disappearing from a viewer's feed
within 0.01 s in both visibility modes.

## Erasure coding (optional archival strategy)

Replication (S3 stores ≥ 3 copies across AZs, plus a CRR copy in a second region) costs roughly 2× the logical size at
the account level (primary + replica bucket; S3's internal redundancy is not billed separately). For cold originals that are
rarely read, erasure coding is cheaper:

* **Scheme.** Reed–Solomon RS(k, m), e.g. RS(10, 4): an object is split into 10 data fragments plus 4 parity fragments,
  stored on 14 different failure domains. Any 4 fragments can be lost. The storage overhead is 1.4× instead of 3× for triple replication.
* **Where it fits.** The quarantine originals after 180 days (today: DEEP_ARCHIVE, which AWS already erasure-codes
  internally), and on-premises/self-hosted tiers (MinIO/RustFS and Ceph support EC pools natively).
* **Costs.** Reads of a degraded object need k fragments and CPU for reconstruction. Small objects waste space (fragment
  minimums), so EC suits large or batched objects. Repair traffic after a node loss is k× the lost data.
* **Not for hot variants.** Hot variants stay replicated: they are read through the CDN, latency matters, and they are small.

This is documented as a strategy; no EC pool is configured in this repository.

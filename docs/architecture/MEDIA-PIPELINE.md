# Media processing pipeline

Implemented by `src/Workers/Instagram.Media.Worker` (`MediaProcessingHandler.cs`) and
`src/Workers/Instagram.Media.Processing` (SkiaSharp image pipeline, ffmpeg video pipeline, scanners, moderation).

## State machine

`Uploaded → Queued → Processing → Ready | Failed | Flagged` (and `Deleted` after a deletion workflow).
Moderation state is tracked separately: `NotReviewed | Approved | PendingReview | Rejected`.

```mermaid
flowchart LR
  A[media.processing-requested] --> B{current status?}
  B -- Ready with variants --> R[re-publish completion<br/>duplicate delivery]
  B -- Flagged / Deleted / permanent Failed --> X[ack, no-op]
  B -- otherwise --> C[Processing<br/>attempt = x-attempt]
  C --> D[download from quarantine<br/>re-hash: size + SHA-256 must match upload]
  D --> E[validate: magic bytes vs declared type]
  E --> F[malware scan<br/>ClamAV or demo scanner]
  F -- infected --> FX[delete original<br/>Failed permanent]
  F -- scanner error --> RT[throw: retry tier]
  F --> G{kind}
  G -- image --> H[decode once, apply EXIF orientation,<br/>8 variants re-encoded from pixels]
  G -- video --> V[ffprobe, renditions 720/480/360p H.264,<br/>HLS remux, poster + thumbs]
  H & V --> M[moderation on the thumbnail]
  M -- allow --> OK[SetReady Approved<br/>publish media.processing-completed]
  M -- review/block --> FL[SetReady PendingReview + Flagged<br/>publish media.flagged]
```

Each derivative step is checkpointed in `media_processing_steps` (`variant:w1080`, `rendition:720p`, `hls:720p`, ...).
On redelivery after a crash, a step whose checkpoint exists and whose object is present in storage (`HEAD`) is skipped.
Derivative keys are deterministic (`m/{shard}/{mediaId}/{variant}.{ext}`, shard derived from the id), so a re-run overwrites instead of duplicating.

## Variants

| Kind | Variants |
|---|---|
| Image | `w1440`, `w1080`, `w720`, `w480`, `w320` (WebP), `thumb` 150 px square (WebP), `w1080-jpg`, `thumb-jpg` (JPEG fallbacks) |
| Video | `720p` / `480p` / `360p` H.264 MP4 (only renditions ≤ the source's short edge), HLS VOD playlists per rendition + `hls/master.m3u8`, `poster` (720 px WebP), `thumb` / `thumb-jpg` |

All derivatives are uploaded with `Cache-Control: public, max-age=31536000, immutable`.

## Safety properties

* **Untrusted input.** The original sits in a non-public quarantine bucket until processing succeeds. Derivatives are
  re-encoded from decoded pixels, which removes EXIF/GPS/XMP/ICC metadata (EXIF orientation is applied to the pixels first,
  so photos do not rotate). The image header is checked against `MaxPixels` (100 MP) and `MaxEdge` before any pixel
  allocation (decompression-bomb guard). ffmpeg runs as a child process with a timeout on a size-limited tmpfs work directory.
* **Integrity.** The worker re-hashes the object it downloads and fails permanently if the size or SHA-256 differs
  from what upload-api verified.
* **Malware scanning.** `ClamAvScanner` (clamd INSTREAM, compose profile `full`) or `DemoSignatureScanner`
  (EICAR string and PE headers only). **The demo scanner is not malware protection.**
* **Moderation.** `DemoKeywordModerationProvider` flags files whose *name* contains configured keywords. It exists
  only to exercise the Flagged → PendingReview → Approved/Rejected workflow and the moderation queue in the dashboard.
  **It is not content moderation and gives no protection.** The `IModerationProvider` interface is where a real classifier
  (e.g. AWS Rekognition `DetectModerationLabels`, Azure AI Content Safety) plugs in.

## Failure handling

| Failure | Behaviour | Evidence |
|---|---|---|
| Worker crash mid-job | Message unacked → RabbitMQ redelivers to another consumer or the restarted worker. Checkpointed steps are skipped. | S06: crash right after the thumbnail step via `Environment.FailFast`; container restarted once, 5 steps skipped on the retry, media ended `Ready` with 7 variants. The media row's `attempts` stayed 1: it counts application retry tiers (`x-attempt`), not broker redeliveries. |
| Transient error (storage, scanner, Cassandra) | Retry tiers 1 s, 5 s, 30 s, 120 s (TTL queues dead-lettering back), then the DLQ. The final attempt records `Failed (transient, exhausted)` and publishes `media.processing-failed`. | unit + integration tests of the consumer host |
| Permanent error (integrity, malware, undecodable, unsupported) | `Failed` with `permanent:` reason, `media.processing-failed` published, message acked (no retry). | security tests, S04 |
| Duplicate delivery | `Ready` + variants → re-publish completion only, no reprocessing. | S07: the same event delivered 5× (same and new message ids) → one set of derivatives, one post, no duplicate feed rows |
| Completion publish fails after `Ready` | Message is not acked, so the redelivery sees `Ready` and re-publishes. No outbox is needed for a pure consumer. | code path above |

## Scaling

The worker scales horizontally on queue depth (Terraform autoscaling policy on `media.processing` backlog).
`Media__Concurrency` bounds concurrent jobs per instance (prefetch = 2 × concurrency). Video transcoding is the
dominant cost; in production it would run on a separate queue/worker class (CPU-optimised instances, or a managed
transcoder) so that image latency is not hurt by long video jobs. This split is **not** implemented here: one queue carries both kinds.

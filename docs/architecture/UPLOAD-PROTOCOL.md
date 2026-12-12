# Resumable upload protocol

Implemented by `src/Services/Instagram.Upload.Api` (`UploadService.cs`). Tested by unit and integration tests
and end-to-end scenarios S01–S05 and S18 ([../testing/TEST-RESULTS.md](../testing/TEST-RESULTS.md)).

## Goals

* A mobile client on a bad network resumes an interrupted upload from the last durable chunk. It never restarts the file.
* Server memory per request is bounded to one chunk, whatever the file size.
* Retries, duplicates and races never corrupt the file, and never produce two media items for one session.
* Content is validated early (first-chunk signature) and fully (whole-file SHA-256) before anything is processed.
* Unscanned bytes are never publicly reachable.

## API

All endpoints require a JWT. Errors are `application/problem+json`.

| Step | Request | Success | Errors |
|---|---|---|---|
| Initiate | `POST /api/uploads/initiate` `{fileName, contentType, totalSize, sha256?, chunkSize?}` | `201` `{sessionId, mediaId, chunkSize, totalChunks, expiresAt, maxParallelChunks}` | `400` bad name or hash, `415` content type not allowed, `413` over the type limit (images 50 MiB, videos 2 GiB), `429` too many open sessions (10 per user) |
| Upload chunk | `PUT /api/uploads/{sessionId}/chunks/{n}` (0-based). Raw body, `Content-Length`, `X-Chunk-Sha256: <hex>` | `200` `{chunkNumber, duplicate, receivedChunks, totalChunks, bytesReceived}` | `400` wrong length or missing header, `409` same chunk already stored with different bytes, `410` session expired/failed/cancelled, `411` no length, `415` first-chunk signature does not match the declared type (session fails), `422` checksum mismatch, `429` more than 8 parallel chunk PUTs per user |
| Status | `GET /api/uploads/{sessionId}/status` | `200` `{status, receivedChunks, bytesReceived, missingRanges:[[from,to],...], expiresAt, failureReason}` | `404` |
| Complete | `POST /api/uploads/{sessionId}/complete` | `200` `{status:"Completed", mediaId, sha256}` (idempotent: a repeat returns the same result) | `409` incomplete (lists `missingRanges`) or completion in progress, `410`, `422` whole-file hash ≠ declared, `503` assembly failed (retry) |
| Cancel | `DELETE /api/uploads/{sessionId}` | `204` | `404` |

Chunk size: 1 MiB by default; a client may request 256 KiB–16 MiB. The gateway's upload route body limit is
8 MiB + 64 KiB, so in the deployed topology chunks above 8 MiB are rejected with `413` at the gateway. Every
chunk except the last must be exactly `chunkSize` bytes.

## Sequence

```mermaid
sequenceDiagram
  autonumber
  participant C as Client
  participant G as Gateway
  participant U as upload-api
  participant P as PostgreSQL
  participant T as ig-uploads-temp
  participant Q as ig-media-quarantine
  participant MQ as RabbitMQ
  C->>G: POST /initiate {size, type, sha256}
  G->>U: (JWT verified, rate limited)
  U->>P: INSERT upload_session (Initiated, expires 24 h)
  U-->>C: 201 {sessionId, mediaId, chunkSize, totalChunks}
  par up to 8 chunks in parallel
    C->>U: PUT /chunks/n (X-Chunk-Sha256)
    U->>U: stream into pooled buffer, hash, (n=0: sniff signature)
    U->>T: PUT tmp/{session}/chunks/{n}-{hash16}
    U->>P: INSERT upload_chunks ON CONFLICT DO NOTHING
    U-->>C: 200 {receivedChunks}
  end
  Note over C,U: connection drops
  C->>U: GET /status
  U-->>C: missingRanges [[37,41]]
  C->>U: PUT only the missing chunks
  C->>U: POST /complete
  U->>P: UPDATE status=Completing WHERE status IN (Uploading) (claim)
  U->>Q: multipart upload originals/{mediaId} (chunks streamed in order, whole-file SHA-256)
  U->>P: BEGIN; status=Completed; INSERT outbox(media.processing-requested); COMMIT
  U-->>C: 200 {mediaId, sha256}
  P-->>MQ: outbox relay publishes (publisher confirms)
  MQ-->>MW: media.processing (see MEDIA-PIPELINE.md)
```

## Correctness arguments

* **Ack only when durable.** A chunk is acknowledged after its bytes are in object storage and its row is in
  PostgreSQL. The client's view ("chunk 37 confirmed") is therefore never ahead of the server's.
* **Concurrent retries of one chunk.** The object key includes the first 16 hex characters of the chunk's hash.
  Two concurrent PUTs with different bytes cannot overwrite each other's object, and the `(session, chunk)` primary key
  decides which one is recorded; the loser gets `409`. Identical bytes are acknowledged as `duplicate: true`.
  Measured in S03: 16 parallel PUTs of one chunk → exactly one stored (1 first write), 14 acknowledged as duplicates, and 1
  rejected with `429` by the per-user parallel-chunk limit (8).
* **Status-driven resume.** `missingRanges` is computed from the chunk table, so after any failure (client crash,
  network cut, upload-api restart, measured in S05) the client re-sends only missing chunks. S01/S02 cut a 100 MB (103,866,987-byte, 100-chunk) video
  upload mid-body four times; 0 already-confirmed chunks were re-transmitted, and 2 MiB (2.02 %) were wasted on the interrupted
  chunks themselves. The media was Ready with 720/480/360p + HLS 31.8 s after completion.
* **Exactly one completion.** Completion is claimed with a conditional `UPDATE`. A crashed completer leaves the session
  `Completing`, and after `CompletionStaleSeconds` (120 s) another call may re-claim it. The quarantine key is
  deterministic (`originals/{mediaId}`), so re-assembly overwrites rather than duplicates. The `Completed` state and the
  `media.processing-requested` event commit in one PostgreSQL transaction (transactional outbox). There is no window where
  the upload is complete but processing was never requested.
* **Integrity end to end.** Per-chunk SHA-256 on arrival, whole-file SHA-256 during assembly (compared with the client's
  declared hash if given), and the media worker re-hashes the quarantined object before processing it.
* **Bounded memory.** A chunk is read into one `ArrayPool` buffer; assembly streams parts (8 MiB) to a multipart upload.
* **Abuse limits.** 10 open sessions per user, 8 concurrent chunk PUTs per user, type-specific size caps, gateway rate limits,
  and early rejection of disguised files (first-chunk signature; S04/security test: an `.exe` declared as `image/jpeg` is
  rejected with `415` on chunk 0 and later calls get `410`).
* **Cleanup.** `UploadSweeper` expires abandoned sessions and deletes their temp chunks. The temp bucket also has a
  lifecycle expiry in production (Terraform), which is the backstop.

## Limits and known gaps

* Sessions live in a single PostgreSQL primary; at production scale this table is sharded by `session_id` or moved to
  a key-value store. It is small (one row per chunk, deleted on completion).
* Upload acceleration (multi-region ingest endpoints, S3 Transfer Acceleration) is not modelled locally.

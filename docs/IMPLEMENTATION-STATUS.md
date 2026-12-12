# Implementation status

This file was maintained throughout the build. Status values mean the same as in
[REQUIREMENTS-TRACEABILITY.md](REQUIREMENTS-TRACEABILITY.md): **Done** means implemented *and* exercised by a test or a
measured run.

## Blockers and environment facts
| Item | Effect |
|---|---|
| The "Section 7 Handout Pack" document was not in the environment | The build brief's summary was used as the specification; noted in every top-level document |
| Creating the private GitHub repository `Instagram-Distributed-System-DotNet` returned HTTP 403 (the session's GitHub access allows only the existing repository) | Delivered on branch `claude/eager-dijkstra-rtx1wi` of the existing repository `michael-maurice/instagram` |
| One 4-vCPU / 16 GB VM; no second machine | All load generation shares the host with the system under test; multi-node results are limited to a 3-node Cassandra cluster on the same host |
| The VM rebooted mid-session (about 09:59 UTC) and ran about 2× slower afterwards | Benchmarks are split into epochs A and B; numbers are compared only within an epoch |
| No AWS credentials (by design) | Terraform is `fmt`- and `validate`-clean but never planned against a real account or applied |
| GitHub Actions not run on GitHub | `.github/workflows/ci.yml` exists; its steps were run locally |

## Phases
| Phase | Status | Notes |
|---|---|---|
| 1 Investigation | Done | Requirements taken from the brief; capacity model in `tools/Instagram.CapacityPlanner` |
| 2 Architecture | Done | Service boundaries, Cassandra model, event contracts, ADR-0001…0010 |
| 3 Core infrastructure | Done | Compose stack: Cassandra, PostgreSQL, Redis, RabbitMQ, RustFS, nginx CDN, YARP gateway, identity, OpenTelemetry, Prometheus, Grafana, Jaeger |
| 4 Core implementation | Done | Resumable upload, media pipeline, storage, graph, posts, hybrid feed |
| 5 Supporting features | Done | Engagement, notifications (SignalR), ranking (gRPC), stories, DMs, Blazor client and `/ops` dashboard. Stories, DMs and the UI have no automated tests |
| 6 Reliability and security | Done | Outboxes, retries/DLQ, reconciliation (counters, orphans), distributed deletion, authorisation, breakers, limiter |
| 7 Testing | Done | See "Test results" |
| 8 Performance engineering | Done | Ramps to 10k rps, comparisons, 2 optimisations re-measured; some comparisons not executed (below) |
| 9 Documentation | Done | README, docs/, 11 diagrams, ADRs |
| 10 GitHub delivery | Partial | Pushed to the working branch; a new repository could not be created (403) |

## Decisions (ADRs)
* 0001 RabbitMQ over Kafka, compared per workload
* 0002 follower bucket doubling
* 0003 hybrid feed
* 0004 two-phase celebrity states
* 0005 shared Social.Data keyspace
* 0006 RustFS instead of MinIO
* 0007 self-managed Cassandra vs Keyspaces
* 0008 likes_by_user reverse index
* 0009 strict vs cached visibility
* 0010 feed admission limiter

## Bugs found by running things, and fixed
* Feed cursor decoding and scanner gaps (unit tests).
* Fan-out visibility measurement polled only after settle, giving a ≥ 6 s floor. Fixed to poll concurrently.
* The upload benchmark used a single-chunk file. Replaced with an 11.6 MB multi-chunk file.
* S06 timed out. The media work directory on a named volume was root-owned, so the worker could not resume. Fixed with a
  Dockerfile `mkdir` + `chown`, and the test fixes up existing volumes.
* S11 failed in the final run (2.27 % 503s while Redis was paused). The cause was the new 128 + 64 feed limiter combined with 1 s
  Redis command timeouts. Timeouts were lowered to 250 ms in compose, the code default and Terraform (Terraform had set none, so
  the client default of 5 s would have applied). The failing TRX and record are kept in `docs/testing/results/superseded/`.
* In the S11 re-run (250 ms timeouts), the test passed its < 1 % threshold, but 50 requests (0.83 %) returned **500**. At the moment
  StackExchange.Redis declared the paused connection dead, it cancelled its queued commands with `TaskCanceledException`, which
  `RedisCircuit.TryAsync` did not catch. A further run showed a second escaping type, `InvalidOperationException` from the
  multiplexer's pipe reader. The final fix makes every non-fatal exception from a cache operation a cache failure that falls back.
  Unit tests cover the teardown exceptions, and the cancellation case was confirmed to fail without the fix. Images were rebuilt
  and every suite re-run.
* Terraform autoscaling watched the wrong queue name (`feed.fanout`, should be `fanout.batches`).
* Maintenance-worker histogram names lacked the `_milliseconds` unit suffix used by the dashboards.
* Several documentation statements that did not match the code were corrected after verification: CRR scope, reconciliation
  scope, profile-cache invalidation, `users_by_username` uniqueness.

## Not executed / not implemented (honest list)
* **Benchmarks not executed:**
  * synchronous vs asynchronous media processing as a measured mode (no synchronous path exists; an estimate is given in
    PERFORMANCE.md)
  * multiple load generators
  * a soak longer than 10 minutes
* **Not implemented:**
  * Cassandra partition-size and compaction-backlog metrics (needs a JMX exporter)
  * account deletion and GDPR export
  * Aurora Global Database
  * cross-region Cassandra networking in Terraform
  * replication of quarantined objects
  * a re-trigger sweep for work lost before its outbox row was written
  * digest-pinned images
  * refresh tokens or OIDC (HS256 JWT)
  * connection-aware preloading using the Network Information API
  * automated UI tests
* **Demo-only:** the malware scanner (EICAR/PE signatures) and moderation (filename keywords) are **not** production
  protection. ClamAV is available behind the `full` profile but was not exercised by the tests.

## Test results (final run, final code and images, 2026-12-12)
| Suite | Passed / total |
|---|---|
| Unit | 72 / 72 |
| Architecture | 12 / 12 |
| Integration (Testcontainers) | 32 / 32 |
| End-to-end / contract / security | 19 / 19 |
| Resilience | 8 / 9 (S14 skipped: opt-in) |
| Resilience, S14 (3-node Cassandra) | 1 / 1 |

* **Totals:** 144 distinct tests passed, 0 failed. All 20 mandatory scenarios passed (S01–S20).
* **S11 was run 3 times:** 0 %, 0.65 % and 0.77 % of requests were shed as 503 while Redis was paused, all within the scenario's
  1 % threshold.
* **Earlier failing and superseded runs** are kept in `testing/results/superseded/`.
* **Details:** [testing/TEST-RESULTS.md](testing/TEST-RESULTS.md), generated from the TRX files.

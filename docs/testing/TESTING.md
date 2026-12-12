# Testing strategy

Results of the actual runs: [TEST-RESULTS.md](TEST-RESULTS.md), generated from the TRX files and scenario records in
[`results/`](results/). Load-test results: [../performance/PERFORMANCE.md](../performance/PERFORMANCE.md).

## Test types

| Type | Project / tool | Runs against | What it covers |
|---|---|---|---|
| Unit | `tests/Instagram.UnitTests` (xUnit) | in-process | Time-UUIDs and buckets, bucket doubling, object keys and signed URLs (nginx-compatible), content sniffing, envelope versioning, SingleFlight, TTL jitter, backoff, upload missing-range maths, feed cursor (no duplicates across pages), merge/dedupe, visibility rules (deleted, moderated, blocked, private, stale after unfollow), celebrity classifier (grace, hysteresis, write budget, pressure), ranking, image pipeline (variants, EXIF strip, orientation, decompression bombs), demo scanner, HLS master playlist |
| Architecture | `tests/Instagram.ArchitectureTests` (NetArchTest + source scans) | assemblies + repo files | Dependency rules between projects, handler placement, immutable versioned events, no `ALLOW FILTERING`, no unbounded scans, every table documents its query, no committed secrets |
| Integration | `tests/Instagram.IntegrationTests` (Testcontainers) | **real** Cassandra, PostgreSQL, Redis, RabbitMQ, RustFS containers | Concurrent idempotent projections, atomic follow + outbox, follower paging across buckets, concurrent likes, feed paging across time buckets, at-least-once consumption, inbox dedupe, retry/backoff, DLQ + replay, Cassandra outbox relay, cache coalescing / L2 / negative caching / cross-instance invalidation / Redis outage, out-of-order chunk assembly |
| Contract | `SecurityAndContractTests` (E2E project) | running stack | Feed page shape, cursor paging, invalid cursor → 400; upload shapes and RFC 7807 problem details |
| Security | `SecurityAndContractTests`, S18, S19 | running stack | JWT rejection, admin role, header spoofing, rate limits, body limits, disguised executables, concurrent registration, cross-user access, private content |
| End-to-end | `tests/Instagram.EndToEndTests` | running stack through the gateway | Scenarios S01–S04, S08–S10, S12a, S16–S19 |
| Concurrency | integration (likes, projections, chunk races), S03, registration test | real stores | Races resolve to one winner; duplicates are idempotent |
| Failure injection / resilience | `tests/Instagram.ResilienceTests` | running stack + Docker control (restart, stop, pause, chaos overlay, 3-node cluster) | S05, S06, S07, S11, S12b, S13, S14, S15, S20 |
| Load / stress / spike / soak | `benchmarks/Instagram.LoadGenerator` + `benchmarks/run-benchmarks.sh` | running stack | Open-model constant arrival rate, ramps to 10k rps, spikes, comparisons; see PERFORMANCE.md |

## The test stack is real

E2E and resilience tests run against the compose stack: the same images, Cassandra, PostgreSQL, Redis, RabbitMQ and RustFS that
`docker compose up` starts. Integration tests use Testcontainers with the same engines. **No in-memory substitutes are used for
any datastore or the broker.** If the stack is not reachable, E2E/resilience tests are reported as skipped (`Not Executed`), not passed.
The scenario recorder writes `Passed`, `Failed` or `NotExecuted` with measurements for every mandatory scenario.

## Running

```bash
dotnet test tests/Instagram.UnitTests -c Release
```

```bash
dotnet test tests/Instagram.ArchitectureTests -c Release
```

```bash
dotnet test tests/Instagram.IntegrationTests -c Release
```

With the stack running (`docker compose up -d`) and seeded (`benchmarks/run-benchmarks.sh seed`):

```bash
dotnet test tests/Instagram.EndToEndTests -c Release
```

```bash
dotnet test tests/Instagram.ResilienceTests -c Release
```

S14 needs about 3 GB of extra RAM and is opt-in:

```bash
IG_E2E_CASSANDRA_CLUSTER=1 dotnet test tests/Instagram.ResilienceTests -c Release --filter "DisplayName~S14"
```

Regenerate the report after copying the run's TRX files and `artifacts/scenarios/*.json` into `docs/testing/results/`:

```bash
python3 scripts/test-report.py
```

Resilience tests stop, pause and restart containers of the `instagram` compose project. Run them on a disposable local stack only.

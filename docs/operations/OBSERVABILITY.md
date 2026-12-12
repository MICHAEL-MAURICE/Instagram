# Observability

Every deployable uses `ServiceDefaults` (`src/BuildingBlocks/Instagram.BuildingBlocks/Hosting`):

* **Logs:** Serilog, compact JSON to stdout, enriched with service name, trace id and correlation id. Framework noise
  (ASP.NET Core, HttpClient, YARP) is at Warning. No request bodies, tokens or passwords are logged.
* **Traces:** OpenTelemetry. ASP.NET Core, HttpClient and gRPC instrumentation, plus custom spans for message publish and
  consume. Trace context is propagated through RabbitMQ headers, so an upload → processing → post → fan-out chain is one trace.
  Exported over OTLP to Jaeger in the `monitoring` profile.
* **Metrics:** OpenTelemetry metrics with a Prometheus scrape endpoint at `/metrics`. Prometheus discovers services by DNS
  (`infrastructure/monitoring/prometheus/prometheus.yml`) and labels them `service`. Histograms are exported in milliseconds and the
  exporter appends the unit, e.g. `ig_feed_latency_ms_milliseconds_bucket`.

## Key metrics

| Metric | Meaning |
|---|---|
| `http_server_request_duration_seconds` | per route/status (ASP.NET Core) |
| `ig_feed_latency_ms`, `ig_feed_celebrity_merge_ms` | feed server time; celebrity merge time |
| `ig_feed_ranking_fallback_total`, `ig_feed_first_page_cache_total{result}`, `ig_feed_push_source_total`, `ig_feed_filtered_total` | ranking fallbacks; first-page cache hits/misses; Redis vs Cassandra push source; visibility filtering |
| `ig_cassandra_query_ms{statement}`, `ig_cassandra_errors_total` | per prepared statement latency (how optimization 1 was found) |
| `ig_cache_hits_total{layer}`, `ig_cache_misses_total{cache}`, `ig_cache_coalesced_total`, `ig_cache_errors_total` | tiered cache |
| `ig_messages_published/consumed/retried/dead_lettered/duplicate_total`, `ig_message_handling_ms`, `ig_message_queue_latency_ms` | messaging (queue latency = time from publish to handler start) |
| `ig_outbox_dispatched_total`, `ig_outbox_failures_total` | outbox relays |
| `ig_fanout_feed_rows_total`, `ig_fanout_batches_published_total`, `ig_fanout_skipped_celebrity_total`, `ig_fanout_completion_ms`, `ig_fanout_queue_lag_ms`, `ig_celebrity_transitions_total` | fan-out and classifier |
| `ig_upload_chunks_confirmed_total`, `ig_uploads_completed_total`, `ig_uploads_resumed_total`, `ig_upload_bytes_total`, `ig_upload_assembly_ms` | uploads |
| `ig_media_processing_ms{kind}`, `ig_media_step_ms{step}`, `ig_media_outcomes_total{outcome}`, `ig_media_steps_skipped_total` | media pipeline (skipped steps = checkpoint reuse after a crash) |
| `ig_storage_op_ms`, `ig_storage_bytes_total` | object storage client |
| `ig_rate_limited_total` | gateway 429s |
| `rabbitmq_queue_messages_ready{queue}` | RabbitMQ Prometheus plugin |

## SLOs and alerts (`infrastructure/monitoring/prometheus/alerts.yml`)

| Alert | Condition | Severity |
|---|---|---|
| FeedLatencyP99High | feed p99 > 1 s for 5 min | page |
| FeedErrorRateHigh | feed 5xx ratio > 1 % for 5 min | page |
| QueueBacklogGrowing | any queue > 10,000 ready for 10 min | ticket |
| DeadLetterQueueNonEmpty | any `*.dlq` non-empty for 5 min | ticket |
| RedisCircuitOpen | > 100 cache errors in 5 min | ticket |
| RankingFallbacks | > 1 fallback/s for 10 min | ticket |

The benchmark SLO (p99 ≤ 500 ms, errors ≤ 1 %, ≥ 95 % of target throughput) is stricter than the paging alert on purpose.

## Dashboards

* Grafana `Instagram — service overview` (`infrastructure/monitoring/grafana/dashboards/instagram-overview.json`, provisioned),
  14 panels: feed latency percentiles, HTTP rate by service/status, cache hit ratio, Cassandra p95 by service, celebrity merge
  and ranking fallbacks, fan-out rows and skips, fan-out completion, queue depth, queue latency, retries/DLQ/duplicates, uploads,
  ingest bytes and assembly, media processing p95, gateway 429s and outbox failures.
* The web app's engineering dashboard (`/ops`, admin only) shows live queue depths, the feed config (strategy, visibility,
  ranking), the celebrity directory, the moderation queue, deletion/replication status and a Prometheus summary served by
  maintenance-worker (`/api/ops/summary`).
* Each feed response includes a `diagnostics` object (strategy, candidate counts, cache hit, timings per stage, ranking fallback).
  The load generator aggregates it into every benchmark result.

## What was verified

The metric names in `alerts.yml`, the dashboard and the ops summary were checked against the live `/metrics` output of the running
services. The dashboard JSON was generated and reviewed but not rendered in Grafana in this session.

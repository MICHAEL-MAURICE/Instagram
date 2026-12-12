# Deployment

## Local (Docker Compose)

Prerequisites: Docker 24+ with Compose v2, .NET SDK 10, ~8 GB free RAM (the base stack uses ~6 GB; the optional 3-node
Cassandra cluster needs ~3 GB more), ffmpeg on the host only for the video E2E scenarios.

```bash
cp .env.example .env
```

```bash
scripts/dev-secrets.sh
```

`dev-secrets.sh` fills `.env` with random local-only secrets (JWT key, URL signing secret, broker/DB passwords). `.env` is git-ignored.

```bash
scripts/build-images.sh
```

Behind a TLS-intercepting HTTPS proxy (as in the environment this was built in), the media-worker image's `apt-get install ffmpeg`
needs the proxy's CA and, when the proxy listens on the host loopback, host networking for the build:

```bash
BUILD_NETWORK=host EXTRA_CA_DIR=/path/to/dir-with-proxy-ca-crt scripts/build-images.sh --prebuilt
```

The CA is mounted only for the build step and removed from the final image.

```bash
docker compose up -d
```

Use `scripts/build-images.sh --prebuilt` where image builds cannot reach NuGet (it publishes on the host, then builds runtime-only images).

| Profile / overlay | Adds |
|---|---|
| (default) | gateway, cdn, web, identity, upload, social, feed, ranking, notifications, 3 workers, Postgres, Cassandra, Redis, RabbitMQ, RustFS |
| `--profile full` | `objectstore-replica` (second S3 endpoint), `clamav` |
| `--profile monitoring` | Prometheus (`127.0.0.1:9090`), Grafana (`127.0.0.1:3000`, dashboard "Instagram — service overview"), Jaeger (`127.0.0.1:16686`) |
| `-f docker-compose.perf.yml` | relaxed per-user gateway limits, fan-out/media tuning knobs |
| `-f docker-compose.replicas.yml` | a second feed-api behind the gateway (round robin, active health checks) |
| `-f docker-compose.chaos.yml` | media worker fault injection (S06) |
| `-p ig-cassandra-cluster -f docker-compose.cassandra-cluster.yml` | standalone 3-node RF=3 cluster (S14) |

Entry points: `http://localhost:8080` (gateway: API and web app), `http://localhost:8088` (CDN). Management UIs are bound to
127.0.0.1 only. `scripts/redeploy.sh feed-api,social-api` rebuilds (prebuilt mode) and recreates the listed services.

Health: every .NET service exposes `/health/live` and `/health/ready` (ready checks its dependencies); compose healthchecks
use `/health/ready`, and `depends_on: service_healthy` orders startup. The Cassandra schema is applied idempotently by social-api
(`Cassandra__ApplySchema=true`; every other service has it off; feed-api waits for social-api to be healthy).

## Production (AWS, Terraform)

`infrastructure/terraform` describes the target deployment. **It has been validated (`terraform validate`), never applied;
no cloud resources were created.**

```bash
cd infrastructure/terraform
```

```bash
terraform init -backend=false
```

```bash
terraform validate
```

Resources by module:

* `modules/region` (instantiated twice: primary and secondary):
  * VPC over 3 AZs, NAT per AZ, S3 gateway endpoint, security groups;
  * S3 buckets with KMS, versioning and lifecycle tiers;
  * ElastiCache (cluster mode), Amazon MQ (RabbitMQ, `CLUSTER_MULTI_AZ`) and Aurora PostgreSQL;
  * Cassandra on EC2 (ASG per AZ, user data writes the rack/DC);
  * Secrets Manager entries;
  * ECS Fargate (ARM64) services behind an ALB with WAF;
  * autoscaling on CPU and on queue backlog per task;
  * Amazon Managed Prometheus and CloudWatch alarms.
* `modules/cdn`: CloudFront distribution with an origin group (primary → secondary bucket), Origin Shield, immutable cache
  policy for `/m/*`, and a trusted key group for signed `/p/*` URLs. The committed `url-signer.pub.pem` is a placeholder public key;
  the private key is not in the repository.
* Root: S3 cross-region replication (RTC), OAC bucket policies, Route 53 failover records with a health check.

Deployment strategy: ECS rolling deployments with `minimum_healthy_percent = 100`, `maximum_percent = 200` and the deployment
circuit breaker with automatic rollback. Tasks get 60 s `stopTimeout` to drain HTTP requests and in-flight messages; the ALB
deregistration delay is 30 s. Schema changes must be backward compatible (additive) because services roll one at a time
(ADR-0005). Secrets are injected from Secrets Manager (`valueFrom`), never baked into images or task definitions.

Autoscaling bounds per service are in `variables.tf` (`services` map). Queue-driven workers also scale on backlog per task:
`media.processing` for media-worker and `fanout.batches` for fanout-worker.

## CI (GitHub Actions, `.github/workflows/ci.yml`)

| Job | Trigger | Steps |
|---|---|---|
| build-and-test | push, PR | restore, build (Release), unit tests, architecture tests, integration tests (Testcontainers: real Cassandra, Postgres, Redis, RabbitMQ, RustFS), vulnerable-package check; TRX uploaded |
| infrastructure | push, PR | `terraform fmt -check`, `init -backend=false`, `validate` (no credentials, nothing applied); `docker compose config` for every overlay |
| e2e | nightly schedule, manual dispatch | generate local secrets, build images, start the stack, seed, E2E + resilience suites, a 20 s smoke ramp (100/250/500 rps; numbers are for the runner only), logs on failure |

The workflow has not run on GitHub from this environment. Each of its steps was executed locally in this session
(see docs/testing/TEST-RESULTS.md).
